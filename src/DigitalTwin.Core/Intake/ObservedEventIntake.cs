using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Core.Intake;

/// <summary>
/// Publishes poller/reconciler observations through the same durable intake path as webhooks.
/// Events whose idempotency key is already in the journal are skipped before capture; the processor
/// still dedupes, so a race between a webhook and a poll is harmless either way.
/// </summary>
public sealed class ObservedEventIntake(IIntakePublisher publisher, ITwinStore store, TimeProvider timeProvider, string? systemId = null)
{
    /// <summary>ADR-055: the watched system this intake captures for (its partition is <paramref name="store"/>); null is the primary.</summary>
    public string? SystemId => systemId;

    private const int MaxEventsPerBatch = 200;

    public async Task<int> PublishAsync(
        IEnumerable<ObservedEvent> events,
        EventSourceKind source,
        IngestionChannel channel,
        CancellationToken ct)
    {
        // Every stage of every watched system is mirrored (ADR-055): nothing is filtered by stage.
        var distinct = events
            .GroupBy(e => e.IdempotencyKey, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        if (distinct.Count == 0)
        {
            return 0;
        }

        var existing = await store.FindExistingIdempotencyKeysAsync(distinct.Select(e => e.IdempotencyKey).ToList(), ct);
        var fresh = distinct
            .Where(e => !existing.Contains(e.IdempotencyKey))
            .OrderBy(e => e.OccurredAt)
            .ToList();

        foreach (var chunk in fresh.Chunk(MaxEventsPerBatch))
        {
            await publisher.CaptureAsync(RawIntakeEvent.ForObservedBatch(chunk, source, channel, timeProvider.GetUtcNow(), systemId), ct);
        }

        return fresh.Count;
    }

    public Task<int> PublishAsync(ObservedEvent observedEvent, IngestionChannel channel, CancellationToken ct)
        => PublishAsync([observedEvent], observedEvent.Source, channel, ct);
}
