using DigitalTwin.Application.Services;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.ReliabilityAndDrift;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Application.Connectors;

/// <summary>
/// The existing single-system sources as connector instances (#78 slice 1). Each wraps today's sync service unchanged, so facts and
/// idempotency keys are identical; per-instance configuration (endpoint, scope, secret reference, webhook route) is slice 2.
/// Intervals and their floors are the ones the polling host always used.
/// </summary>
public static class SourceConnectorSchedules
{
    public static TimeSpan Seconds(int configured, int floor) => TimeSpan.FromSeconds(Math.Max(floor, configured));
}

public sealed class GitHubConnector(
    IGitHubSyncService gitHub,
    IGitHubRateLimitProvider rateLimits,
    IDriftReconciliation drift,
    IOptions<PollingOptions> options, PlatformDefinition platform,
    ConnectorInstanceDefinition? instance = null) : ITwinConnector
{
    public const string Repositories = "repositories";
    public const string Board = "board";
    private readonly object _gate = new();
    private bool? _needsFullBackfill;
    private int _backoffCounter;

    public ConnectorDescriptor Descriptor { get; } = new(instance?.Id ?? $"github:{platform.SystemSlug}", ConnectorKind.GitHub, platform.SystemSlug, platform.GitHub.Org);

    public IReadOnlyList<ConnectorSchedule> Schedules { get; } =
    [
        new(Repositories, SourceConnectorSchedules.Seconds(options.Value.GitHubPollSeconds, 180)),
        new(Board, SourceConnectorSchedules.Seconds(options.Value.GitHubBoardPollSeconds, 180))
    ];

    public async Task<ConnectorPollResult> PollAsync(string scheduleName, CancellationToken ct)
    {
        if (scheduleName == Board)
        {
            await gitHub.SyncBoardOnlyAsync(ct);
            return ConnectorPollResult.Done;
        }

        bool runFullBackfill;
        lock (_gate)
        {
            // A REST pause at the first poll defers the full backfill until GitHub answers again.
            _needsFullBackfill ??= rateLimits.IsRestPaused(out _);
            // Stretch reconciliation 3x when in backoff mode (<1,000 remaining).
            if (_needsFullBackfill == false && rateLimits.IsRestBackoff() && (++_backoffCounter % 3) != 0)
            {
                return new ConnectorPollResult(Note: "skipped: GitHub REST backoff");
            }
            if (_needsFullBackfill == true && rateLimits.IsRestPaused(out _))
            {
                return new ConnectorPollResult(Note: "skipped: GitHub REST paused");
            }
            runFullBackfill = _needsFullBackfill == true;
        }

        await gitHub.SyncAsync(fullBackfill: runFullBackfill, ct);
        if (runFullBackfill && !rateLimits.IsRestPaused(out _))
        {
            lock (_gate)
            {
                _needsFullBackfill = false;
            }
        }
        await drift.EvaluateAsync(ct);
        return ConnectorPollResult.Done;
    }

    public async Task<ConnectorPollResult> BackfillAsync(CancellationToken ct)
    {
        await gitHub.SyncAsync(fullBackfill: true, ct);
        return ConnectorPollResult.Done;
    }
}

/// <remarks>The default instance observes the primary system; an extra instance (#78) observes its own system's Octopus and skips the
/// drift evaluation, which covers the primary system only.</remarks>
public sealed class OctopusConnector(
    IOctopusSyncService octopus,
    IDriftReconciliation drift,
    IOptions<PollingOptions> options,
    PlatformDefinition platform,
    ConnectorInstanceDefinition? instance = null) : ITwinConnector
{
    private readonly bool _evaluatesDrift = instance is null || instance.IsDefault;

    public ConnectorDescriptor Descriptor { get; } = new(instance?.Id ?? $"octopus:{platform.SystemSlug}", ConnectorKind.Octopus, platform.SystemSlug,
        $"{platform.Octopus.Url.TrimEnd('/')}/{platform.Octopus.SpaceId}");

    public IReadOnlyList<ConnectorSchedule> Schedules { get; } = [new("poll", SourceConnectorSchedules.Seconds(options.Value.OctopusPollSeconds, 20))];

    public async Task<ConnectorPollResult> PollAsync(string scheduleName, CancellationToken ct)
    {
        await octopus.SyncAsync(fullBackfill: false, ct);
        if (_evaluatesDrift)
        {
            await drift.EvaluateAsync(ct);
        }
        return ConnectorPollResult.Done;
    }

    public async Task<ConnectorPollResult> BackfillAsync(CancellationToken ct)
    {
        await octopus.SyncAsync(fullBackfill: true, ct);
        return ConnectorPollResult.Done;
    }
}

public sealed class AzureConnector(
    IAzureSyncService azure,
    IDriftReconciliation drift,
    IOptions<PollingOptions> options,
    PlatformDefinition platform,
    ConnectorInstanceDefinition? instance = null) : ITwinConnector
{
    private readonly bool _evaluatesDrift = instance is null || instance.IsDefault;

    public ConnectorDescriptor Descriptor { get; } = new(instance?.Id ?? $"azure:{platform.SystemSlug}", ConnectorKind.Azure, platform.SystemSlug,
        $"{platform.Azure.SubscriptionId}/{string.Join(",", platform.Azure.ResourceGroups)}");

    public IReadOnlyList<ConnectorSchedule> Schedules { get; } = [new("poll", SourceConnectorSchedules.Seconds(options.Value.AzurePollSeconds, 30))];

    public async Task<ConnectorPollResult> PollAsync(string scheduleName, CancellationToken ct)
    {
        await azure.SyncAsync(fullBackfill: false, ct);
        if (_evaluatesDrift)
        {
            await drift.EvaluateAsync(ct);
        }
        return ConnectorPollResult.Done;
    }

    public async Task<ConnectorPollResult> BackfillAsync(CancellationToken ct)
    {
        await azure.SyncAsync(fullBackfill: true, ct);
        return ConnectorPollResult.Done;
    }
}

public sealed class ProbeConnector(IHealthProbeService probes, IDriftReconciliation drift, IOptions<PollingOptions> options, PlatformDefinition platform) : ITwinConnector
{
    public ConnectorDescriptor Descriptor { get; } = new($"probes:{platform.SystemSlug}", ConnectorKind.Probe, platform.SystemSlug,
        string.Join(",", platform.DeliveryStageNames));

    public IReadOnlyList<ConnectorSchedule> Schedules { get; } = [new("probe", SourceConnectorSchedules.Seconds(options.Value.ProbeIntervalSeconds, 20))];

    public async Task<ConnectorPollResult> PollAsync(string scheduleName, CancellationToken ct)
    {
        await probes.ProbeAllAsync(ct);
        await drift.EvaluateAsync(ct);
        return ConnectorPollResult.Done;
    }

    public async Task<ConnectorPollResult> BackfillAsync(CancellationToken ct)
    {
        await probes.ProbeAllAsync(ct);
        return ConnectorPollResult.Done;
    }
}

/// <summary>Drift covers the primary system only, so an extra GitHub instance (#78 slice 5) evaluates none.</summary>
public sealed class NoDriftReconciliation : IDriftReconciliation
{
    public static readonly NoDriftReconciliation Instance = new();

    public Task<IReadOnlyList<DriftFinding>> EvaluateAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DriftFinding>>([]);
}
