using DigitalTwin.Core.Observation;

namespace DigitalTwin.Core.Connectors;

/// <summary>
/// An extra Octopus instance's identity inside the poller: its cursor and the scope of its fact keys (#78). <paramref name="WritesReadModels"/>:
/// the instance is its system's own Octopus (another watched system than the primary), so it also writes that system's read models,
/// which live in the system's own partition (ADR-055).
/// </summary>
public sealed record OctopusInstanceScope(string InstanceId, bool WritesReadModels = false);

/// <summary>An extra Azure instance's identity inside the poller: its cursor and the scope of its fact keys (#78 slice 4).</summary>
public sealed record AzureInstanceScope(string InstanceId);

/// <summary>An extra GitHub instance's identity inside the poller: its cursor and the scope of its fact keys (#78 slice 5).</summary>
public sealed record GitHubInstanceScope(string InstanceId);

/// <summary>
/// Facts from an extra connector instance get their idempotency key scoped by the instance id, so two instances of the same tool
/// (whose event ids repeat, for example <c>Events-123</c>) never dedupe each other. Default instances keep today's keys, so the
/// journal does not fork.
/// </summary>
public static class ConnectorFactScope
{
    /// <summary>Scopes the keys of freshly normalized facts in place (they belong to the caller) and returns them.</summary>
    public static IReadOnlyList<ObservedEvent> Apply(IReadOnlyList<ObservedEvent> facts, string? extraInstanceId)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!string.IsNullOrEmpty(extraInstanceId))
        {
            var prefix = extraInstanceId + "|";
            foreach (var fact in facts.Where(f => !f.IdempotencyKey.StartsWith(prefix, StringComparison.Ordinal)))
            {
                fact.IdempotencyKey = prefix + fact.IdempotencyKey;
            }
        }
        return facts;
    }
}
