using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Projections;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Core.Intake;

/// <summary>The normalized facts of one raw intake record that belong to one watched system's partition (ADR-055).</summary>
public sealed record SystemFacts(string SystemId, IReadOnlyList<ObservedEvent> Events);

/// <summary>
/// ADR-055: normalizes a raw intake record and splits its facts by the watched system they belong to, so each system's
/// journal and read models only ever hold that system's facts.
/// <list type="bullet">
/// <item>A record that names its system (an extra connector instance's webhook or poll) belongs to that system, state included.</item>
/// <item>Otherwise each fact goes where <see cref="SystemRouter"/> says from what the fact itself names (repository, Octopus
/// space, Azure scope); platform-level and unrecognized facts, and the default connectors' state observations, stay with the
/// primary system. A webhook whose facts all belong to another system is normalized with that system's rules.</item>
/// </list>
/// Every fact is stamped with its <see cref="ObservedEvent.SystemId"/>. With one watched system nothing is routed.
/// </summary>
public sealed class IntakePartitioner(SystemRegistry registry, IntakeSystemResolver resolver, SystemRouter router)
{
    public IReadOnlyList<SystemFacts> Normalize(RawIntakeEvent raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var named = resolver.Named(raw);
        var system = named ?? registry.Primary;
        var events = IntakeNormalizer.Normalize(raw, system);
        if (named is not null || registry.Systems.Count == 1 || events.Count == 0)
        {
            return [Stamp(system.SystemSlug, events)];
        }

        var targets = events.Select(e => TargetOf(e, system)).ToList();
        if (raw.Kind != IntakeKind.ObservedBatch && targets.All(t => ReferenceEquals(t, targets[0])) && !ReferenceEquals(targets[0], system))
        {
            // A default connector's webhook about another system: that system's stage and pipeline rules apply.
            return [Stamp(targets[0].SystemSlug, IntakeNormalizer.Normalize(raw, targets[0]))];
        }
        return events.Zip(targets)
            .GroupBy(x => x.Second.SystemSlug, StringComparer.OrdinalIgnoreCase)
            .Select(g => Stamp(g.Key, g.Select(x => x.First).ToList()))
            .ToList();
    }

    private PlatformDefinition TargetOf(ObservedEvent fact, PlatformDefinition receiver)
    {
        if (StateObservations.IsStateEvent(fact))
        {
            return receiver;
        }
        var route = router.Route(fact);
        return route.Scope == FactScope.System && registry.Find(route.SystemId) is { } owner ? owner : receiver;
    }

    private static SystemFacts Stamp(string systemId, IReadOnlyList<ObservedEvent> events)
    {
        foreach (var e in events)
        {
            e.SystemId = systemId;
        }
        return new SystemFacts(systemId, events);
    }
}
