using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Application.Services;

/// <summary>One mirrored system as the platform view shows it.</summary>
public sealed record SystemSummaryDto(
    string Id,
    string Name,
    string GitHubOrg,
    IReadOnlyList<string> Repositories,
    IReadOnlyList<string> Pipelines,
    string OctopusUrl,
    string OctopusSpaceId,
    string AzureSubscriptionId,
    IReadOnlyList<string> AzureResourceGroups,
    IReadOnlyList<string> Stages,
    string ProductionStage,
    IReadOnlyDictionary<string, string> ProductionVersions,
    int? ActiveDriftCount,
    int EventsLast24Hours);

public sealed record PlatformSystemsDto(DateTimeOffset GeneratedAt, IReadOnlyList<SystemSummaryDto> Systems, int PlatformEventsLast24Hours, int UnrecognizedEventsLast24Hours, bool ScanLimitReached);

/// <summary>A journal event with its route; never carries the source payload.</summary>
public sealed record RoutedEventDto(
    DateTimeOffset OccurredAt,
    EventSourceKind Source,
    string EventType,
    string Summary,
    FactScope Scope,
    string? SystemId,
    string? RepositoryId,
    string? PipelineId,
    string? StageName,
    string? DeployableName,
    string? Actor,
    EventOutcome Outcome,
    string? SourceUrl,
    string? Locator);

/// <remarks><c>ScanLimitReached</c>: the journal window held more events than one scan reads, so older matches may be missing; narrow <c>since</c>.</remarks>
public sealed record SystemEventsDto(string SystemId, DateTimeOffset Since, int Count, IReadOnlyList<RoutedEventDto> Events, bool ScanLimitReached);

public sealed record SystemEventGroupDto(string SystemId, int Count, IReadOnlyList<RoutedEventDto> Events);

public sealed record PlatformEventsDto(DateTimeOffset Since, IReadOnlyList<SystemEventGroupDto> Systems, IReadOnlyList<RoutedEventDto> Platform, int UnrecognizedCount, bool ScanLimitReached);

public sealed record UnrecognizedEventsDto(DateTimeOffset Since, int Count, IReadOnlyList<RoutedEventDto> Events, bool ScanLimitReached);

/// <summary>
/// Answers questions per system and across the platform by routing journal events through the <see cref="SystemRouter"/>.
/// Routing happens on read, so the journal is scanned with a bounded over-fetch and then filtered.
/// </summary>
public sealed class SystemQueryService(ITwinStore store, SystemRouter router, TimeProvider clock)
{
    public const int MaxLimit = 500;
    private const int MaxScan = 5000;
    private const int MinScan = 500;
    private const int ScanFactor = 5;

    public async Task<PlatformSystemsDto> ListSystemsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var recent = await RouteAsync(now.AddHours(-24), null, null, MaxScan, ct);
        var deliveries = await store.GetDeliveriesAsync(300, ct);
        var activeDrift = (await store.GetDriftFindingsAsync(includeResolved: false, ct)).Count;
        var registry = router.Registry;

        var systems = registry.Systems.Select(system => new SystemSummaryDto(
            system.SystemSlug,
            system.SystemName,
            system.GitHub.Org,
            system.GitHub.ObservedRepositories.Where(r => !r.Equals(system.GitHub.TwinRepository, StringComparison.OrdinalIgnoreCase)).ToList(),
            system.Pipelines.Where(p => !p.IsTwinObserver).Select(p => p.Id).ToList(),
            system.Octopus.Url,
            system.Octopus.SpaceId,
            system.Azure.SubscriptionId,
            system.Azure.ResourceGroups,
            system.DeliveryStageNames,
            system.ProductionStage,
            ProductionVersions(system, deliveries),
            // Drift is evaluated for the primary system only until drift takes a system explicitly (#79 slice 2).
            ReferenceEquals(system, registry.Primary) ? activeDrift : null,
            recent.Count(r => r.Route.Scope == FactScope.System && string.Equals(r.Route.SystemId, system.SystemSlug, StringComparison.OrdinalIgnoreCase))))
            .ToList();

        return new PlatformSystemsDto(
            now,
            systems,
            recent.Count(r => r.Route.Scope == FactScope.Platform),
            recent.Count(r => r.Route.Scope == FactScope.Unrecognized),
            recent.Count >= MaxScan);
    }

    public async Task<SystemEventsDto?> GetSystemEventsAsync(string systemId, DateTimeOffset? since, string? stage, int limit, CancellationToken ct)
    {
        var system = router.Registry.Find(systemId);
        if (system is null)
        {
            return null;
        }
        var from = since ?? clock.GetUtcNow().AddHours(-24);
        var take = Clamp(limit);
        var scan = ScanFor(take);
        var routed = await RouteAsync(from, stage, null, scan, ct);
        var events = routed
            .Where(r => r.Route.Scope == FactScope.System && string.Equals(r.Route.SystemId, system.SystemSlug, StringComparison.OrdinalIgnoreCase))
            .Take(take)
            .Select(ToDto)
            .ToList();
        return new SystemEventsDto(system.SystemSlug, from, events.Count, events, routed.Count >= scan);
    }

    public async Task<PlatformEventsDto> GetPlatformEventsAsync(DateTimeOffset? since, string? stage, int limitPerSystem, CancellationToken ct)
    {
        var from = since ?? clock.GetUtcNow().AddHours(-24);
        var take = Clamp(limitPerSystem);
        var routed = await RouteAsync(from, stage, null, MaxScan, ct);
        var groups = router.Registry.Systems
            .Select(system =>
            {
                var mine = routed.Where(r => r.Route.Scope == FactScope.System && string.Equals(r.Route.SystemId, system.SystemSlug, StringComparison.OrdinalIgnoreCase)).ToList();
                return new SystemEventGroupDto(system.SystemSlug, mine.Count, mine.Take(take).Select(ToDto).ToList());
            })
            .ToList();
        var platform = routed.Where(r => r.Route.Scope == FactScope.Platform).Take(take).Select(ToDto).ToList();
        return new PlatformEventsDto(from, groups, platform, routed.Count(r => r.Route.Scope == FactScope.Unrecognized), routed.Count >= MaxScan);
    }

    public async Task<UnrecognizedEventsDto> GetUnrecognizedEventsAsync(DateTimeOffset? since, int limit, CancellationToken ct)
    {
        var from = since ?? clock.GetUtcNow().AddDays(-7);
        var take = Clamp(limit);
        var routed = await RouteAsync(from, null, null, MaxScan, ct);
        var events = routed
            .Where(r => r.Route.Scope == FactScope.Unrecognized)
            .Take(take)
            .Select(ToDto)
            .ToList();
        return new UnrecognizedEventsDto(from, events.Count, events, routed.Count >= MaxScan);
    }

    private async Task<List<(ObservedEvent Event, FactRoute Route)>> RouteAsync(DateTimeOffset since, string? stage, EventSourceKind? source, int scan, CancellationToken ct)
    {
        var events = await store.QueryEventsAsync(since, null, source, null, stage, null, scan, ct);
        return events.OrderByDescending(e => e.OccurredAt).Select(e => (e, router.Route(e))).ToList();
    }

    private static Dictionary<string, string> ProductionVersions(PlatformDefinition system, IReadOnlyList<Core.ReleaseAndDelivery.DeliveryExecutionSnapshot> deliveries)
        => deliveries
            .Where(d => d.State == "succeeded"
                && d.DeployableName is not null
                && d.StageName.Equals(system.ProductionStage, StringComparison.OrdinalIgnoreCase)
                && system.OctopusProjectPipelines.ContainsKey(d.ProjectSlug))
            .GroupBy(d => d.DeployableName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.FinishedAt).First().ReleaseVersion, StringComparer.OrdinalIgnoreCase);

    private static RoutedEventDto ToDto((ObservedEvent Event, FactRoute Route) routed)
    {
        var (e, route) = routed;
        return new RoutedEventDto(e.OccurredAt, e.Source, e.EventType, e.Summary, route.Scope, route.SystemId, route.RepositoryId,
            route.PipelineId ?? e.PipelineId, e.StageName, e.DeployableName, e.Actor, e.Outcome, e.SourceUrl, route.Locator);
    }

    private static int Clamp(int limit) => Math.Clamp(limit, 1, MaxLimit);

    private static int ScanFor(int take) => Math.Clamp(take * ScanFactor, MinScan, MaxScan);
}
