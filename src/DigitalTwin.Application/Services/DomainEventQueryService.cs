using DigitalTwin.Core.Configuration;
using DigitalTwin.Application.Pipelines;
using DigitalTwin.Core.Normalization;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.ReleaseAndDelivery;
using DigitalTwin.Core.Systems;
using DigitalTwin.Core.Translation;

namespace DigitalTwin.Application.Services;

/// <remarks><c>ScanLimitReached</c>: the window held more facts than one scan reads, so older events may be missing; narrow <c>since</c>.</remarks>
public sealed record DomainEventsDto(
    DateTimeOffset Since,
    string TranslatorVersion,
    int Count,
    IReadOnlyList<DomainEvent> Events,
    int UnrecognizedCount,
    bool ScanLimitReached);

/// <summary>A journal fact behind a domain event, without its vendor payload.</summary>
public sealed record EvidenceFactDto(
    long Id,
    string IdempotencyKey,
    EventSourceKind Source,
    string EventType,
    DateTimeOffset OccurredAt,
    string Summary,
    string? Actor,
    string? SourceUrl,
    TranslationOutcome Disposition,
    string RuleId,
    string? Reason);

public sealed record DomainEventExplanationDto(DomainEvent Event, IReadOnlyList<EvidenceFactDto> Evidence);

public sealed record UnrecognizedChangesDto(
    DateTimeOffset Since,
    int Count,
    IReadOnlyList<DomainEvent> Changes,
    int UnclaimedFactCount,
    bool ScanLimitReached);

public sealed record TranslationRulesDto(string TranslatorVersion, int SchemaVersion, IReadOnlyList<string> EventTypes, IReadOnlyList<TranslationRule> Rules);

/// <summary>
/// Domain events (#75) derived on read: scans the journal window (plus a look-back for correlation), routes each fact
/// (#79), extracts step-1 keys and runs the pure <see cref="DomainTranslator"/>. No table and no write path, so a
/// translator change applies to history immediately and replays are identical by construction.
/// </summary>
public sealed class DomainEventQueryService(ITwinStore store, SystemRouter router, TimeProvider clock, PipelineShapeService? shapes = null, ISystemStores? partitions = null,
    TwinOverrides? overrides = null)
{
    /// <summary>ADR-055: facts are read from every watched system's partition; the router and translator keep each system's apart.</summary>
    private IEnumerable<(string? SystemId, ITwinStore Store)> Partitions
        => partitions is null ? [(null, store)] : partitions.SystemIds.Select(id => ((string?)id, partitions.Partition(id)));

    public const int MaxLimit = 500;
    private const int MaxScan = 5000;

    /// <summary>Facts this far before <c>since</c> are translated too, so promotions and deployments that began earlier still correlate.</summary>
    private static readonly TimeSpan LookBack = TimeSpan.FromHours(24);

    public async Task<DomainEventsDto> QueryAsync(DateTimeOffset? since, string? systemId, string? deployable, string? stage, string? type, int limit, CancellationToken ct)
    {
        var from = since ?? clock.GetUtcNow().AddHours(-24);
        var (result, _, scanLimit) = await TranslateAsync(from, ct);
        var events = result.Events
            .Where(e => e.OccurredAt >= from)
            .Where(e => Matches(e.SystemId, systemId))
            .Where(e => Matches(e.Deployable, deployable) || Matches(e.PipelineId, deployable))
            .Where(e => Matches(e.Stage, stage))
            .Where(e => Matches(e.Type, type))
            .OrderByDescending(e => e.OccurredAt)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .Take(Clamp(limit))
            .ToList();
        var unrecognized = result.Events.Count(e => e.OccurredAt >= from && e.Type == DomainEventTypes.UnrecognizedInfrastructureChange && Matches(e.SystemId, systemId));
        return new DomainEventsDto(from, TranslationRules.Version, events.Count, events, unrecognized, scanLimit);
    }

    public async Task<DomainEventExplanationDto?> ExplainAsync(string id, DateTimeOffset? since, CancellationToken ct)
    {
        var from = since ?? clock.GetUtcNow().AddDays(-7);
        var (result, facts, _) = await TranslateAsync(from, ct);
        var ev = result.Events.FirstOrDefault(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (ev is null)
        {
            return null;
        }
        var byKey = facts.GroupBy(f => f.IdempotencyKey, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var dispositions = result.Dispositions.GroupBy(d => d.IdempotencyKey, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var evidence = ev.EvidenceKeys
            .Where(k => byKey.ContainsKey(k) && dispositions.ContainsKey(k))
            .Select(k =>
            {
                var f = byKey[k];
                var d = dispositions[k];
                return new EvidenceFactDto(f.Id, f.IdempotencyKey, f.Source, f.EventType, f.OccurredAt, f.Summary, f.Actor, f.SourceUrl, d.Outcome, d.RuleId, d.Reason);
            })
            .OrderBy(e => e.OccurredAt)
            .ToList();
        return new DomainEventExplanationDto(ev, evidence);
    }

    public async Task<UnrecognizedChangesDto> GetUnrecognizedAsync(DateTimeOffset? since, string? systemId, int limit, CancellationToken ct)
    {
        var from = since ?? clock.GetUtcNow().AddDays(-7);
        var (result, facts, scanLimit) = await TranslateAsync(from, ct);
        var changes = result.Events
            .Where(e => e.OccurredAt >= from && e.Type == DomainEventTypes.UnrecognizedInfrastructureChange && Matches(e.SystemId, systemId))
            .OrderByDescending(e => e.OccurredAt)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .Take(Clamp(limit))
            .ToList();
        var inWindow = facts.Where(f => f.OccurredAt >= from).Select(f => f.IdempotencyKey).ToHashSet(StringComparer.Ordinal);
        var unclaimed = result.Dispositions.Count(d => d.RuleId == TranslationRules.UnclaimedRuleId && inWindow.Contains(d.IdempotencyKey));
        return new UnrecognizedChangesDto(from, changes.Count, changes, unclaimed, scanLimit);
    }

    public static TranslationRulesDto GetRules()
        => new(TranslationRules.Version, DomainEvent.CurrentSchemaVersion, DomainEventTypes.All, TranslationRules.All);

    private async Task<(TranslationResult Result, IReadOnlyList<ObservedEvent> Facts, bool ScanLimitReached)> TranslateAsync(DateTimeOffset from, CancellationToken ct)
    {
        // One translation per window start is reused briefly, so an agent's query-then-explain does not scan twice.
        var now = clock.GetUtcNow();
        var cached = _cache;
        if (cached is not null && cached.From == from && now - cached.At < CacheFor)
        {
            return cached.Value;
        }
        var factList = new List<ObservedEvent>();
        var provenance = new List<ReleaseProvenance>();
        foreach (var (systemId, partition) in Partitions)
        {
            factList.AddRange(await partition.QueryEventsAsync(from - LookBack, null, null, null, null, null, MaxScan, ct));
            var releases = await partition.GetReleasesAsync(ProvenanceReleases, ct);
            provenance.AddRange(systemId is null ? Provenance(releases, router.Registry) : Provenance(releases, router.Registry, systemId));
        }
        var facts = factList.OrderByDescending(e => e.OccurredAt).Take(MaxScan).ToList();
        var inputs = facts.Select(f => new TranslationInput(f, router.Route(f), ObservedFactKeys.Extract(f)));
        var shapesNow = shapes is null ? [] : router.Registry.Systems.Select(s => shapes.Get(s.SystemSlug)?.Current).OfType<PipelineShape>().ToList();
        var value = (DomainTranslator.Translate(inputs, router.Registry, asOf: now, provenance: provenance, shapes: shapesNow,
            healthWindows: overrides?.HealthWindows), facts, facts.Count >= MaxScan);
        _cache = new CachedTranslation(from, now, value);
        return value;
    }

    /// <summary>
    /// Release version → commit from the Octopus release projection (the change chain's "release → commit" link). A release whose
    /// pipeline more than one system declares is skipped rather than guessed (ADR-050).
    /// </summary>
    public static IReadOnlyList<ReleaseProvenance> Provenance(IEnumerable<ReleaseSnapshot> releases, SystemRegistry registry)
        => releases
            .Where(r => !string.IsNullOrWhiteSpace(r.GitCommitSha) && !string.IsNullOrWhiteSpace(r.Version) && !string.IsNullOrWhiteSpace(r.PipelineId))
            .Select(r => (Release: r, System: registry.FindBySinglePipelineOwner(r.PipelineId)))
            .Where(x => x.System is not null)
            .Select(x => new ReleaseProvenance(x.System!.SystemSlug, x.Release.PipelineId, x.Release.Version, x.Release.GitCommitSha!))
            .ToList();

    /// <summary>ADR-055: releases read from one system's partition are that system's, when the system declares the release's pipeline.</summary>
    private static List<ReleaseProvenance> Provenance(IEnumerable<ReleaseSnapshot> releases, SystemRegistry registry, string systemId)
    {
        var system = registry.Find(systemId);
        return system is null
            ? []
            : releases
                .Where(r => !string.IsNullOrWhiteSpace(r.GitCommitSha) && !string.IsNullOrWhiteSpace(r.Version) && !string.IsNullOrWhiteSpace(r.PipelineId))
                .Where(r => system.Pipelines.Any(p => string.Equals(p.Id, r.PipelineId, StringComparison.OrdinalIgnoreCase)))
                .Select(r => new ReleaseProvenance(system.SystemSlug, r.PipelineId, r.Version, r.GitCommitSha!))
                .ToList();
    }

    /// <summary>How many recent releases are read for provenance: several weeks of production releases across every deployable.</summary>
    private const int ProvenanceReleases = 500;

    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);
    private CachedTranslation? _cache;

    private sealed record CachedTranslation(DateTimeOffset From, DateTimeOffset At, (TranslationResult, IReadOnlyList<ObservedEvent>, bool) Value);

    private static bool Matches(string? value, string? filter)
        => string.IsNullOrWhiteSpace(filter) || string.Equals(value, filter, StringComparison.OrdinalIgnoreCase);

    private static int Clamp(int limit) => Math.Clamp(limit, 1, MaxLimit);
}
