using System.Collections.Concurrent;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Projections;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Application.Services;

/// <summary>
/// ADR-055: the twin's questions answered for one watched system, from that system's partition and with that system's
/// stages, pipelines and rules. No system (or the primary's id) is the primary system's service, as before ADR-055.
/// </summary>
public sealed class SystemViews(
    SystemRegistry registry,
    ISystemStores partitions,
    TwinQueryService primary,
    IGitHubRateLimitProvider rateLimitProvider,
    IIntakeQueueMonitor intakeMonitor,
    TimeProvider timeProvider)
{
    private readonly ConcurrentDictionary<string, TwinQueryService> _views = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The query service for <paramref name="systemId"/>; null when the twin does not watch that system.</summary>
    public TwinQueryService? Queries(string? systemId)
    {
        if (string.IsNullOrWhiteSpace(systemId) || string.Equals(systemId, registry.Primary.SystemSlug, StringComparison.OrdinalIgnoreCase))
        {
            return primary;
        }
        var system = registry.Find(systemId);
        if (system is null)
        {
            return null;
        }
        return _views.GetOrAdd(system.SystemSlug, _ =>
        {
            var store = partitions.Partition(system.SystemSlug);
            // Time travel within the partition's journal; the blob archive holds the primary system's days only (ADR-055).
            var timeTravel = new TwinTimeTravel(store, new DisabledJournalArchive(), timeProvider);
            return new TwinQueryService(store, timeTravel, rateLimitProvider, intakeMonitor, system);
        });
    }
}
