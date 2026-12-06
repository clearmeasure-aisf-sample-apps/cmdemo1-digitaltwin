using DigitalTwin.Application.Connectors;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Ports;

namespace DigitalTwin.Application.Workers;

public sealed record HistoryBackfillReport(
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    DateTimeOffset Since,
    int Days,
    IReadOnlyList<HistoryBackfillSource> Sources);

public sealed record HistoryBackfillSource(string Id, string Kind, bool Succeeded, string? Error);

/// <summary>
/// Reconciliation backfill (ADR-066): re-reads Octopus history (deployments, releases, tasks, interruptions, audit events) back
/// <c>days</c> days, and GitHub's full backfill, through the same snapshot and event code as a poll. State observations are
/// upserts that publish only changed content and events are deduped by idempotency key, so a run can be repeated safely.
/// Runs detached from callers, so an HTTP timeout never cancels it.
/// </summary>
public sealed class HistoryBackfillService(
    ConnectorHost connectors,
    HistoryBackfillWindow window,
    IRealtimeEventPublisher realtime,
    TimeProvider timeProvider)
{
    public const int MaxDays = 60;
    private readonly Lock _lock = new();
    private Task<HistoryBackfillReport>? _current;

    public bool Running => _current is { IsCompleted: false };
    public HistoryBackfillReport? LastReport { get; private set; }
    public string? LastError { get; private set; }

    public Task<HistoryBackfillReport> StartOrJoin(int days)
    {
        lock (_lock)
        {
            if (_current is { IsCompleted: false })
            {
                return _current;
            }
            _current = Task.Run(async () =>
            {
                try
                {
                    var report = await RunAsync(Math.Clamp(days, 1, MaxDays), CancellationToken.None);
                    LastError = null;
                    return LastReport = report;
                }
                catch (Exception ex)
                {
                    LastError = $"{ex.GetType().Name}: {ex.GetBaseException().Message}";
                    throw;
                }
            });
            return _current;
        }
    }

    private async Task<HistoryBackfillReport> RunAsync(int days, CancellationToken ct)
    {
        var startedAt = timeProvider.GetUtcNow();
        var since = startedAt.AddDays(-days);
        IReadOnlyList<ConnectorBackfillResult> results;
        using (window.Open(since))
        {
            results = await connectors.BackfillAllAsync(c => c.Descriptor.Kind is ConnectorKind.Octopus or ConnectorKind.GitHub, ct);
        }
        var finishedAt = timeProvider.GetUtcNow();
        await realtime.PublishStateRefreshedAsync("history-backfill-completed", finishedAt, ct);
        return new HistoryBackfillReport(startedAt, finishedAt, since, days,
            results.Select(r => new HistoryBackfillSource(r.Connector.InstanceId, r.Connector.Kind.ToString(), r.Succeeded, r.Error)).ToList());
    }
}
