using DigitalTwin.Application.Intake;
using DigitalTwin.Application.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Application.Workers;

/// <summary>
/// Runs raw intake retention, then journal retention, once a day (first run shortly after start; every few hours while
/// journal retention has capped days left over). Around each run the
/// index shedder checks the database's free space: at the size quota it sheds the optional raw intake index and
/// retention runs on the short relief cadence until the index can be restored.
/// </summary>
public sealed partial class RawIntakeRetentionHostedService(
    RawIntakeRetentionService retention,
    RawIntakeIndexShedder shedder,
    IOptions<IndexSheddingOptions> sheddingOptions,
    JournalRetentionService journalRetention,
    IOptions<JournalRetentionOptions> journalOptions,
    IOptions<RetentionOptions> retentionOptions,
    IOptions<PollingOptions> pollingOptions,
    TimeProvider timeProvider,
    ILogger<RawIntakeRetentionHostedService> logger) : BackgroundService
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Raw intake retention: archived {Days} day(s), {Events} event(s); skipped: {Skipped}")]
    private partial void LogRun(int days, int events, string? skipped);

    [LoggerMessage(Level = LogLevel.Information, Message = "Journal retention: archived {Days} day(s), removed {State} superseded state and {Lifecycle} lifecycle row(s); skipped: {Skipped}; days left over: {Backlog}")]
    private partial void LogJournal(int days, int state, int lifecycle, string? skipped, bool backlog);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Journal retention: index statistics refresh failed (not fatal; asynchronous auto-update statistics catches up): {Error}")]
    private partial void LogJournalStatisticsFailed(string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Journal retention failed; next attempt at the next interval")]
    private partial void LogJournalFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Raw intake retention failed; next attempt at the next interval")]
    private partial void LogFailed(Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Index shedding: {Action} {Index} at {FreePercent}% free (freed {FreedMb} MB); present: {Present}; error: {Error}")]
    private partial void LogShedding(IndexSheddingAction action, string index, double? freePercent, double freedMb, bool present, string? error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Index shedding check failed; next check after the next retention run")]
    private partial void LogSheddingFailed(Exception ex);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!pollingOptions.Value.EnableBackgroundWorkers || !retentionOptions.Value.Enabled)
        {
            return;
        }
        await ShedOrRestoreAsync(stoppingToken);
        // While relieving a full database there is nothing to wait for: start pruning right after startup settles.
        await Task.Delay(shedder.UnderPressure ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(10), timeProvider, stoppingToken);
        while (true)
        {
            try
            {
                var report = await retention.StartOrJoin(null).WaitAsync(stoppingToken);
                var archived = report.Days.Sum(d => d.Archived);
                LogRun(report.Days.Count, archived, report.Skipped);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogFailed(ex);
            }

            // Independent of raw retention: one failing must not keep the other from running for another day.
            var backlog = await RunJournalRetentionAsync(stoppingToken);

            await ShedOrRestoreAsync(stoppingToken);
            await Task.Delay(NextDelay(shedder.UnderPressure, backlog, sheddingOptions.Value.ReliefInterval, journalOptions.Value.BacklogInterval, retentionOptions.Value.Interval), timeProvider, stoppingToken);
        }
    }

    /// <summary>One journal retention pass, logged; true when it left days over (the next pass comes on the backlog cadence).</summary>
    public async Task<bool> RunJournalRetentionAsync(CancellationToken ct)
    {
        if (!journalOptions.Value.Enabled)
        {
            return false;
        }
        try
        {
            var journal = await journalRetention.StartOrJoin(JournalRetentionRequest.Scheduled).WaitAsync(ct);
            var superseded = journal.Days.Sum(d => d.SupersededStateRemoved);
            var lifecycle = journal.Days.Sum(d => d.LifecycleRemoved);
            LogJournal(journal.Days.Count, superseded, lifecycle, journal.Skipped, journal.Backlog);
            if (journal.StatisticsError is not null)
            {
                LogJournalStatisticsFailed(journal.StatisticsError);
            }
            return journal.Backlog;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogJournalFailed(ex);
            return false;
        }
    }

    /// <summary>The shortest cadence that applies: relief while the database is full, backlog while journal days are left over, else daily.</summary>
    public static TimeSpan NextDelay(bool underPressure, bool journalBacklog, TimeSpan relief, TimeSpan backlog, TimeSpan interval)
    {
        var delay = interval;
        if (journalBacklog && backlog < delay)
        {
            delay = backlog;
        }
        if (underPressure && relief < delay)
        {
            delay = relief;
        }
        return delay;
    }

    private async Task ShedOrRestoreAsync(CancellationToken ct)
    {
        try
        {
            var before = shedder.Status;
            var status = await shedder.EvaluateAsync(ct);
            if (status.Present != before.Present || status.LastError is not null || status.Present is false)
            {
                LogShedding(status.LastAction, status.Index, status.FreePercent, status.FreedMb, status.Present, status.LastError);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogSheddingFailed(ex);
        }
    }
}
