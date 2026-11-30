using DigitalTwin.Application.Connectors;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Ports;
using DigitalTwin.Application.Intake;
using DigitalTwin.Application.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Application.Workers;

public interface IBackfillCoordinator
{
    Task<BackfillReport> RebuildAllAsync(string reason, CancellationToken ct);
}

public sealed record BackfillReport(
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    bool GitHubOk,
    bool OctopusOk,
    bool AzureOk,
    bool ProbesOk,
    int ActiveDriftCount,
    IReadOnlyList<string> Notes);

public sealed partial class BackfillCoordinator(
    ConnectorHost connectors,
    IDriftReconciliation drift,
    IRealtimeEventPublisher realtime,
    TimeProvider timeProvider) : IBackfillCoordinator, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<BackfillReport> RebuildAllAsync(string reason, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var startedAt = timeProvider.GetUtcNow();
            var notes = new List<string> { $"Trigger: {reason}" };

            // Sources first, in parallel; probes after them, as always (they enrich what the sources just observed).
            var results = (await connectors.BackfillAllAsync(c => c.Descriptor.Kind != ConnectorKind.Probe, ct)).ToList();
            results.AddRange(await connectors.BackfillAllAsync(c => c.Descriptor.Kind == ConnectorKind.Probe, ct));
            notes.AddRange(results.Where(r => !r.Succeeded).Select(r => $"{Label(r.Connector.Kind)}: {r.Error}"));

            var drifts = await drift.EvaluateAsync(ct);
            var finishedAt = timeProvider.GetUtcNow();
            await realtime.PublishStateRefreshedAsync("backfill-completed", finishedAt, ct);

            return new BackfillReport(startedAt, finishedAt, Ok(ConnectorKind.GitHub), Ok(ConnectorKind.Octopus), Ok(ConnectorKind.Azure),
                Ok(ConnectorKind.Probe), drifts.Count, notes);

            bool Ok(ConnectorKind kind) => results.Any(r => r.Connector.Kind == kind) && results.Where(r => r.Connector.Kind == kind).All(r => r.Succeeded);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The note prefix each source has always had in backfill reports.</summary>
    internal static string Label(ConnectorKind kind) => kind switch
    {
        ConnectorKind.Probe => "Probes",
        ConnectorKind.Aws => "AWS",
        _ => kind.ToString()
    };

    public void Dispose() => _gate.Dispose();
}

/// <summary>Seeds the baseline, runs the startup backfill, then hands every connector's polls to the <see cref="ConnectorHost"/>.</summary>
public sealed partial class TwinPollingHostedService(
    IBackfillCoordinator backfill,
    ConnectorHost connectors,
    ProjectionBaselineSeeder baseline,
    IOptions<PollingOptions> options,
    ILogger<TwinPollingHostedService> logger) : BackgroundService
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Seeded existing read models into the raw store as baseline state observations")]
    private partial void LogBaselineSeeded();
    [LoggerMessage(Level = LogLevel.Information, Message = "Starting initial digital twin backfill...")]
    private partial void LogBackfillStarting();

    [LoggerMessage(Level = LogLevel.Information, Message = "Initial backfill completed: GitHub={Gh}, Octopus={Octo}, Azure={Az}, Probes={Pr}, ActiveDrifts={Dr}")]
    private partial void LogBackfillCompleted(bool gh, bool octo, bool az, bool pr, int dr);

    [LoggerMessage(Level = LogLevel.Error, Message = "Initial backfill failed; reconciliation timers will retry")]
    private partial void LogBackfillError(Exception ex);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.EnableBackgroundWorkers)
        {
            return;
        }

        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        try
        {
            if (await baseline.SeedIfNeededAsync(stoppingToken))
            {
                LogBaselineSeeded();
            }
            LogBackfillStarting();
            var report = await backfill.RebuildAllAsync("startup-backfill", stoppingToken);
            LogBackfillCompleted(report.GitHubOk, report.OctopusOk, report.AzureOk, report.ProbesOk, report.ActiveDriftCount);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            LogBackfillError(ex);
        }

        await connectors.RunAsync(stoppingToken);
    }
}
