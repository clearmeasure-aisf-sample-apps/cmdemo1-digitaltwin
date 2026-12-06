namespace DigitalTwin.Core.Connectors;

/// <summary>The kinds of infrastructure the twin connects to. <see cref="Aws"/> is reserved for the AWS connector (#81, parked).</summary>
public enum ConnectorKind
{
    GitHub,
    Octopus,
    Azure,
    Aws,
    Probe
}

/// <summary>
/// One connector instance: its kind, a unique instance id (e.g. <c>octopus:cmdemo1</c>), the system it serves and a human-readable scope
/// (the org, Octopus space, Azure subscription or probe set it covers). Never carries a secret.
/// </summary>
public sealed record ConnectorDescriptor(string InstanceId, ConnectorKind Kind, string SystemId, string Scope);

/// <summary>A named poll of a connector and how often the host runs it.</summary>
public sealed record ConnectorSchedule(string Name, TimeSpan Interval);

/// <summary>What one poll or backfill reports back. <see cref="ShapeMayHaveChanged"/> feeds pipeline-shape discovery (#80).</summary>
public sealed record ConnectorPollResult(bool ShapeMayHaveChanged = false, string? Note = null)
{
    public static readonly ConnectorPollResult Done = new();
}

/// <summary>
/// The connector contract: subscribe (webhooks) and/or poll infrastructure, emitting neutral facts into the durable intake.
/// The host owns scheduling, isolation and health; a connector only does its work and throws when it cannot.
/// </summary>
public interface ITwinConnector
{
    ConnectorDescriptor Descriptor { get; }

    IReadOnlyList<ConnectorSchedule> Schedules { get; }

    Task<ConnectorPollResult> PollAsync(string scheduleName, CancellationToken ct);

    Task<ConnectorPollResult> BackfillAsync(CancellationToken ct);
}

public enum ConnectorStatus
{
    /// <summary>Not run yet.</summary>
    Pending,
    Healthy,
    Unhealthy,
    /// <summary>Its system was removed from the twin's config, so it no longer polls (ADR-060).</summary>
    Retired
}

/// <summary>A connector instance's health as operators see it. <see cref="LastError"/> is an exception message, never a secret.</summary>
public sealed record ConnectorHealth(
    string InstanceId,
    ConnectorKind Kind,
    string SystemId,
    string Scope,
    ConnectorStatus Status,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? LastSuccessAt,
    double? LagSeconds,
    int ConsecutiveFailures,
    string? LastError,
    long Runs,
    DateTimeOffset? LastShapeSignalAt,
    string? LastShapeSignal,
    long WebhookRejections = 0,
    DateTimeOffset? LastWebhookRejectionAt = null,
    string? LastWebhookRejection = null);
