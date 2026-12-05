using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Pipelines;

namespace DigitalTwin.Application.Pipelines;

/// <summary>Captures a shape change through the durable intake path, so it survives restarts and becomes a domain event.</summary>
public sealed class JournalPipelineShapeChangeSink(ObservedEventIntake intake) : IPipelineShapeChangeSink
{
    public Task PublishAsync(string systemId, PipelineShapeChange change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);
        var fact = PipelineShapeChangedFact.Create(systemId, change.BeforeFingerprint, change.AfterFingerprint, change.Diff, change.At);
        return intake.PublishAsync(fact, IngestionChannel.Probe, ct);
    }
}
