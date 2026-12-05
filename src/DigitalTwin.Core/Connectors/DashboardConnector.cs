namespace DigitalTwin.Core.Connectors;

/// <summary>
/// The public dashboard's view of one connector instance (#78): which connector, for which system, and whether it is
/// keeping up. The scope (repository, Octopus space, Azure subscription) and the last error or webhook-rejection text
/// stay on the keyed <c>/api/connectors</c>, like the other addresses the dashboard does not show.
/// </summary>
public sealed record DashboardConnector(
    string InstanceId,
    ConnectorKind Kind,
    string SystemId,
    ConnectorStatus Status,
    double? LagSeconds,
    int ConsecutiveFailures,
    long WebhookRejections)
{
    /// <summary>Projects a connector's health onto the dashboard view, dropping scope and error text.</summary>
    public static DashboardConnector From(ConnectorHealth health)
    {
        ArgumentNullException.ThrowIfNull(health);
        return new(health.InstanceId, health.Kind, health.SystemId, health.Status, health.LagSeconds,
            health.ConsecutiveFailures, health.WebhookRejections);
    }
}
