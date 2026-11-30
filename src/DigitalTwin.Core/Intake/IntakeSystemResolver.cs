using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Core.Intake;

/// <summary>
/// The system whose rules normalize a raw intake record: the system of the extra connector instance whose webhook route received it
/// (#78), otherwise the primary system, exactly as before.
/// </summary>
public sealed class IntakeSystemResolver(SystemRegistry registry, ConnectorInstanceCatalog catalog)
{
    /// <summary>Raw intake header naming the extra connector instance that received a webhook. Written by the twin only.</summary>
    public const string ConnectorHeader = "X-Twin-Connector";

    public PlatformDefinition For(RawIntakeEvent raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return catalog.Find(raw.Header(ConnectorHeader)) is { } instance ? registry.Find(instance.SystemId) ?? registry.Primary : registry.Primary;
    }
}
