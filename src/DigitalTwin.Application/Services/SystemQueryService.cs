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
    int EventsLast24Hours,
    bool Retired = false);

public sealed record PlatformSystemsDto(DateTimeOffset GeneratedAt, IReadOnlyList<SystemSummaryDto> Systems, int PlatformEventsLast24Hours, int UnrecognizedEventsLast24Hours, bool ScanLimitReached);

/// <summary>One system on the public platform view: what it runs and how busy it is. Cloud and Octopus addresses stay behind the twin key.</summary>
public sealed record DashboardSystemDto(
    string Id,
    string Name,
    IReadOnlyList<string> Stages,
    string ProductionStage,
    IReadOnlyDictionary<string, string> ProductionVersions,
    int? ActiveDriftCount,
    int EventsLast24Hours,
    bool Retired = false);

public sealed record DashboardSystemsDto(DateTimeOffset GeneratedAt, IReadOnlyList<DashboardSystemDto> Systems, int PlatformEventsLast24Hours, int UnrecognizedEventsLast24Hours, bool ScanLimitReached);

/// <summary>A recent event on the public per-system view: the same fields the dashboard's event ticker already shows.</summary>
public sealed record DashboardSystemEventDto(DateTimeOffset OccurredAt, EventSourceKind Source, string EventType, string Summary, string? StageName, string? DeployableName, EventOutcome Outcome, string? SourceUrl);

public sealed record DashboardSystemEventsDto(string SystemId, string Name, int Count, IReadOnlyList<DashboardSystemEventDto> Events);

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
/// Routing happens on read, so the journal is scanned with a bounded over-fetch and then filtered. ADR-055: the scan covers every
/// watched system's partition, and each system's deliveries and drift come from its own partition.
/// </summary>
public sealed class SystemQueryService(ITwinStore store, SystemRouter router, TimeProvider clock, ISystemStores? partitions = null, SystemLifecycle? lifecycle = null)
{
    private IEnumerable<ITwinStore> Partitions => partitions is null ? [store] : partitions.SystemIds.Select(partitions.Partition);

    private ITwinStore? PartitionOf(PlatformDefinition system)
        => partitions is not null && partitions.SystemIds.Contains(system.SystemSlug, StringComparer.OrdinalIgnoreCase)
            ? partitions.Partition(system.SystemSlug)
            : ReferenceEquals(system, router.Registry.Primary) ? store : null;

    public const int MaxLimit = 500;
    public const int DashboardEventLimit = 25;
    private const int MaxScan = 5000;
    private const int MinScan = 500;
    private const int ScanFactor = 5;

    public async Task<PlatformSystemsDto> ListSystemsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var recent = await RouteAsync(now.AddHours(-24), null, null, MaxScan, ct);
        var registry = router.Registry;
        var deliveriesBySystem = new Dictionary<string, IReadOnlyList<Core.ReleaseAndDelivery.DeliveryExecutionSnapshot>>(StringComparer.OrdinalIgnoreCase);
        var driftBySystem = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        foreach (var system in registry.Systems)
        {
            var partition = PartitionOf(system);
            // A system without a partition of its own (ADR-046 routing on read) shares the primary store; ProductionVersions
            // keeps only its own Octopus projects.
            deliveriesBySystem[system.SystemSlug] = await (partition ?? store).GetDeliveriesAsync(300, ct);
            driftBySystem[system.SystemSlug] = partition is null ? null : (await partition.GetDriftFindingsAsync(includeResolved: false, ct)).Count;
        }

        var systems = registry.Systems.Select(system => new SystemSummaryDto(
            system.SystemSlug,
            system.SystemName,
            system.GitHub.Org,
            ActiveRepositories(system),
            // The twin's repository is listed but its observer pipeline is not: the twin observes the platform, it is not a deployable of it (ADR-050).
            system.Pipelines.Where(p => p is { IsTwinObserver: false, IsRetired: false }).Select(p => p.Id).ToList(),
            system.Octopus.Url,
            system.Octopus.SpaceId,
            system.Azure.SubscriptionId,
            system.Azure.ResourceGroups,
            system.DeliveryStageNames,
            system.ProductionStage,
            ProductionVersions(system, deliveriesBySystem[system.SystemSlug]),
            driftBySystem[system.SystemSlug],
            recent.Count(r => r.Route.Scope == FactScope.System && string.Equals(r.Route.SystemId, system.SystemSlug, StringComparison.OrdinalIgnoreCase)),
            // ADR-060: a retired system stays listed, with its history, and is marked retired.
            lifecycle?.IsRetired(system.SystemSlug) ?? false))
            .ToList();

        return new PlatformSystemsDto(
            now,
            systems,
            recent.Count(r => r.Route.Scope == FactScope.Platform),
            recent.Count(r => r.Route.Scope == FactScope.Unrecognized),
            recent.Count >= MaxScan);
    }

    /// <summary>
    /// The system's repositories as they are today: observed repositories minus retired ones, plus the twin's own repository, which
    /// deploys through the system's lifecycle. Retired repositories stay observed for history; they are just not listed.
    /// </summary>
    private static List<string> ActiveRepositories(PlatformDefinition system)
        => system.GitHub.ObservedRepositories
            .Append(system.GitHub.TwinRepository)
            .Where(r => !string.IsNullOrWhiteSpace(r) && !system.GitHub.RetiredRepositories.Contains(r, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>The dashboard's platform view: <see cref="ListSystemsAsync"/> without addresses or subscription ids.</summary>
    public async Task<DashboardSystemsDto> GetDashboardSystemsAsync(CancellationToken ct)
    {
        var all = await ListSystemsAsync(ct);
        return new DashboardSystemsDto(
            all.GeneratedAt,
            all.Systems.Select(s => new DashboardSystemDto(s.Id, s.Name, s.Stages, s.ProductionStage, s.ProductionVersions, s.ActiveDriftCount, s.EventsLast24Hours, s.Retired)).ToList(),
            all.PlatformEventsLast24Hours,
            all.UnrecognizedEventsLast24Hours,
            all.ScanLimitReached);
    }

    /// <summary>The dashboard's per-system view: the system's latest events in the last 24 hours, at most <see cref="DashboardEventLimit"/>.</summary>
    public async Task<DashboardSystemEventsDto?> GetDashboardSystemEventsAsync(string systemId, CancellationToken ct)
    {
        var system = router.Registry.Find(systemId);
        var events = system is null ? null : await GetSystemEventsAsync(system.SystemSlug, null, null, DashboardEventLimit, ct);
        if (system is null || events is null)
        {
            return null;
        }
        return new DashboardSystemEventsDto(
            system.SystemSlug,
            system.SystemName,
            events.Count,
            events.Events.Select(e => new DashboardSystemEventDto(e.OccurredAt, e.Source, e.EventType, e.Summary, e.StageName, e.DeployableName, e.Outcome, e.SourceUrl)).ToList());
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
        var events = new List<ObservedEvent>();
        foreach (var partition in Partitions)
        {
            events.AddRange(await partition.QueryEventsAsync(since, null, source, null, stage, null, scan, ct));
        }
        return events.OrderByDescending(e => e.OccurredAt).Take(scan).Select(e => (e, router.Route(e))).ToList();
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
