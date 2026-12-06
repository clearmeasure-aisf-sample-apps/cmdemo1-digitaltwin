using DigitalTwin.Application.Configuration;
using DigitalTwin.Application.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Application.Workers;

/// <summary>Runs the twin config reconciler (#77) two minutes after start, then every ten minutes.</summary>
public sealed partial class TwinConfigHostedService(
    TwinConfigReconciler reconciler,
    IOptions<PollingOptions> pollingOptions,
    TimeProvider timeProvider,
    ILogger<TwinConfigHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    [LoggerMessage(Level = LogLevel.Information, Message = "Twin config: {State} at {Revision}")]
    private partial void LogRun(string state, string? revision);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Twin config reconcile failed; next attempt at the next interval")]
    private partial void LogFailed(Exception ex);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!pollingOptions.Value.EnableBackgroundWorkers)
        {
            return;
        }
        try
        {
            // ADR-059: retirements in the stored last good config apply before the first poll.
            await reconciler.ApplyStoredAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            LogFailed(ex);
        }
        await Task.Delay(TimeSpan.FromMinutes(2), timeProvider, stoppingToken);
        using var timer = new PeriodicTimer(Interval, timeProvider);
        do
        {
            try
            {
                var status = await reconciler.RunAsync(stoppingToken);
                LogRun(status.State, status.LastGood?.Sha);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogFailed(ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
