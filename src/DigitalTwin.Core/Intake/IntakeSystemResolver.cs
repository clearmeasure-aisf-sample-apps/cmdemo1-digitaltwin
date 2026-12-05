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

    /// <summary>Raw intake header naming that instance's system at receipt, so replays survive the instance being removed.</summary>
    public const string SystemHeader = "X-Twin-System";

    public PlatformDefinition For(RawIntakeEvent raw) => Named(raw) ?? registry.Primary;

    /// <summary>The system the record names (its system header, or the extra connector instance that received it); null for the default connectors.</summary>
    public PlatformDefinition? Named(RawIntakeEvent raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return registry.Find(raw.Header(SystemHeader))
            ?? (catalog.Find(raw.Header(ConnectorHeader)) is { } instance ? registry.Find(instance.SystemId) : null);
    }
}
