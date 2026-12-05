using System.Text.Json;
using DigitalTwin.Core.Observation;

namespace DigitalTwin.Core.Pipelines;

/// <summary>
/// The journaled fact for one change of a system's discovered pipeline shape (#80). One row per real change, keyed by the
/// before and after fingerprints, so rediscovering the same change never adds a row.
/// </summary>
public static class PipelineShapeChangedFact
{
    public const string EventType = "twin.pipeline.shape.changed";
    public const string SubjectType = "pipeline-shape";

    /// <summary>At most this many differences are kept in the payload; the count in the summary is always the full one.</summary>
    public const int MaxDifferences = 50;

    public static ObservedEvent Create(string systemId, string beforeFingerprint, string afterFingerprint,
        IReadOnlyList<PipelineDriftFinding> differences, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(differences);
        var change = $"{beforeFingerprint}->{afterFingerprint}";
        var payload = JsonSerializer.Serialize(new
        {
            before = beforeFingerprint,
            after = afterFingerprint,
            differenceCount = differences.Count,
            differences = differences.Take(MaxDifferences).Select(d => new { kind = d.Kind, subject = d.Subject, title = d.Title, severity = d.Severity.ToString() })
        });
        return new ObservedEvent
        {
            EventId = $"pipeline-shape-{systemId}-{afterFingerprint}",
            IdempotencyKey = $"pipeline-shape:{systemId}:{change}",
            Source = EventSourceKind.Twin,
            SourceEventId = change,
            EventType = EventType,
            SubjectType = SubjectType,
            SubjectId = systemId,
            Predicate = "changed",
            OccurredAt = at,
            IngestedAt = at,
            Channel = IngestionChannel.Probe,
            Actor = "twin-pipeline-discovery",
            Summary = $"Pipeline shape changed: {differences.Count} difference{(differences.Count == 1 ? "" : "s")}",
            PayloadJson = payload
        };
    }
}
