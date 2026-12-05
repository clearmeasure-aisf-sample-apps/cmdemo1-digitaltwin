using DigitalTwin.Core.Pipelines;

namespace DigitalTwin.Application.Pipelines;

/// <summary>Where a real pipeline shape change goes besides the in-memory history: the journal, as a Twin fact (#80).</summary>
public interface IPipelineShapeChangeSink
{
    Task PublishAsync(string systemId, PipelineShapeChange change, CancellationToken ct);
}
