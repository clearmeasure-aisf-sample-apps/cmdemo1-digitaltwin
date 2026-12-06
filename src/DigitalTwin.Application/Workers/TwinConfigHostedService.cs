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
    ILogger<TwinConfigHostedService> logger,
    TimeSpan? firstRun = null,
    TimeSpan? interval = null) : BackgroundService
{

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
        await ApplyStoredAsync(stoppingToken);
        await Task.Delay(firstRun ?? TimeSpan.FromMinutes(2), timeProvider, stoppingToken);
        using var timer = new PeriodicTimer(interval ?? TimeSpan.FromMinutes(10), timeProvider);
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

    /// <summary>ADR-060: retirements in the stored last good config apply before the first poll.</summary>
    private async Task ApplyStoredAsync(CancellationToken stoppingToken)
    {
        try
        {
            await reconciler.ApplyStoredAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            LogFailed(ex);
        }
    }
}
