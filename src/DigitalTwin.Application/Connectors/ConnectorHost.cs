using DigitalTwin.Core.Systems;
using DigitalTwin.Core.Connectors;
using Microsoft.Extensions.Logging;

namespace DigitalTwin.Application.Connectors;

/// <summary>Result of one connector's backfill.</summary>
public sealed record ConnectorBackfillResult(ConnectorDescriptor Connector, bool Succeeded, string? Error);

/// <summary>
/// Runs every schedule of every connector instance on its own timer. Runs are isolated: a failing instance is marked unhealthy with
/// its reason and every other instance keeps delivering. Health per instance is kept in memory for REST, MCP and the dashboard.
/// </summary>
public sealed partial class ConnectorHost
{
    private readonly IReadOnlyList<ITwinConnector> _connectors;
    private readonly TimeProvider _clock;
    private readonly ILogger<ConnectorHost> _logger;
    private readonly Dictionary<string, HealthState> _health;
    private readonly SystemLifecycle? _lifecycle;

    public ConnectorHost(IEnumerable<ITwinConnector> connectors, TimeProvider clock, ILogger<ConnectorHost> logger, SystemLifecycle? lifecycle = null)
    {
        ArgumentNullException.ThrowIfNull(connectors);
        _connectors = connectors.ToList();
        _clock = clock;
        _logger = logger;
        _lifecycle = lifecycle;
        var duplicates = _connectors.GroupBy(c => c.Descriptor.InstanceId, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (duplicates.Count > 0)
        {
            throw new InvalidOperationException("Connector instance ids must be unique: " + string.Join(", ", duplicates));
        }
        _health = _connectors.ToDictionary(c => c.Descriptor.InstanceId, _ => new HealthState(), StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<ConnectorDescriptor> Connectors => _connectors.Select(c => c.Descriptor).ToList();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Connector {InstanceId} {Operation} failed")]
    private partial void LogRunFailed(Exception ex, string instanceId, string operation);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connector {InstanceId} signalled a possible pipeline shape change: {Reason}")]
    private partial void LogShapeSignal(string instanceId, string reason);

    /// <summary>Runs every schedule until <paramref name="ct"/> is cancelled.</summary>
    public Task RunAsync(CancellationToken ct)
        => Task.WhenAll(_connectors.SelectMany(c => c.Schedules.Select(s => RunScheduleAsync(c, s, ct))));

    /// <summary>Runs one poll now, isolated and recorded. Returns false when it failed.</summary>
    public async Task<bool> RunOnceAsync(ITwinConnector connector, string scheduleName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connector);
        if (IsRetired(connector))
        {
            // ADR-059: a retired system is no longer observed; its connectors stay listed, marked retired.
            return true;
        }
        return await RecordAsync(connector, scheduleName, () => connector.PollAsync(scheduleName, ct), ct) is null;
    }

    /// <summary>Backfills every connector in parallel; one failing does not stop the others.</summary>
    public async Task<IReadOnlyList<ConnectorBackfillResult>> BackfillAllAsync(Func<ITwinConnector, bool>? include, CancellationToken ct)
    {
        var selected = _connectors.Where(c => !IsRetired(c) && (include?.Invoke(c) ?? true)).ToList();
        // Task.Run: a connector's synchronous start (e.g. building a client) never delays the others or the caller's thread.
        var results = await Task.WhenAll(selected.Select(c => Task.Run(async () =>
        {
            var error = await RecordAsync(c, "backfill", () => c.BackfillAsync(ct), ct);
            return new ConnectorBackfillResult(c.Descriptor, error is null, error);
        }, ct)));
        return results;
    }

    /// <summary>Records a webhook refused for <paramref name="instanceId"/> (for example, signed with another connector's secret). Unknown ids are ignored.</summary>
    public void RecordWebhookRejection(string instanceId, string reason)
    {
        if (!_health.TryGetValue(instanceId, out var h))
        {
            return;
        }
        lock (h)
        {
            h.WebhookRejections++;
            h.LastWebhookRejectionAt = _clock.GetUtcNow();
            h.LastWebhookRejection = reason;
        }
    }

    public IReadOnlyList<ConnectorHealth> GetHealth()
    {
        var now = _clock.GetUtcNow();
        return _connectors.Select(c =>
        {
            var d = c.Descriptor;
            var h = _health[d.InstanceId];
            lock (h)
            {
                var status = IsRetired(c) ? ConnectorStatus.Retired
                    : h.Runs == 0 ? ConnectorStatus.Pending
                    : h.ConsecutiveFailures > 0 ? ConnectorStatus.Unhealthy : ConnectorStatus.Healthy;
                return new ConnectorHealth(d.InstanceId, d.Kind, d.SystemId, d.Scope, status, h.LastAttemptAt, h.LastSuccessAt,
                    h.LastSuccessAt is { } ok ? Math.Round((now - ok).TotalSeconds, 1) : null,
                    h.ConsecutiveFailures, h.LastError, h.Runs, h.LastShapeSignalAt, h.LastShapeSignal,
                    h.WebhookRejections, h.LastWebhookRejectionAt, h.LastWebhookRejection);
            }
        }).ToList();
    }

    private bool IsRetired(ITwinConnector connector) => _lifecycle?.IsRetired(connector.Descriptor.SystemId) ?? false;

    private async Task RunScheduleAsync(ITwinConnector connector, ConnectorSchedule schedule, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(schedule.Interval, _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await RunOnceAsync(connector, schedule.Name, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>Returns null on success, else the failure message.</summary>
    private async Task<string?> RecordAsync(ITwinConnector connector, string operation, Func<Task<ConnectorPollResult>> run, CancellationToken ct)
    {
        var id = connector.Descriptor.InstanceId;
        var h = _health[id];
        var startedAt = _clock.GetUtcNow();
        lock (h)
        {
            h.LastAttemptAt = startedAt;
        }
        try
        {
            var result = await run();
            var finishedAt = _clock.GetUtcNow();
            lock (h)
            {
                h.Runs++;
                h.LastSuccessAt = finishedAt;
                h.ConsecutiveFailures = 0;
                h.LastError = null;
                if (result.ShapeMayHaveChanged)
                {
                    h.LastShapeSignalAt = finishedAt;
                    h.LastShapeSignal = result.Note ?? operation;
                }
            }
            if (result.ShapeMayHaveChanged)
            {
                LogShapeSignal(id, result.Note ?? operation);
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            lock (h)
            {
                h.Runs++;
                h.ConsecutiveFailures++;
                h.LastError = $"{operation}: {ex.Message}";
            }
            LogRunFailed(ex, id, operation);
            return ex.Message;
        }
    }

    private sealed class HealthState
    {
        public DateTimeOffset? LastAttemptAt { get; set; }
        public DateTimeOffset? LastSuccessAt { get; set; }
        public int ConsecutiveFailures { get; set; }
        public string? LastError { get; set; }
        public long Runs { get; set; }
        public DateTimeOffset? LastShapeSignalAt { get; set; }
        public string? LastShapeSignal { get; set; }
        public long WebhookRejections { get; set; }
        public DateTimeOffset? LastWebhookRejectionAt { get; set; }
        public string? LastWebhookRejection { get; set; }
    }
}
