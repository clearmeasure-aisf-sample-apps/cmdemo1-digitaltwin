using DigitalTwin.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Application.Intake;

public sealed class IndexSheddingOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Shed the optional raw intake index when less than this share of the database cap is free.</summary>
    public double ShedBelowFreePercent { get; set; } = 5;

    /// <summary>Restore it only once at least this share is free again (hysteresis: no drop/create flapping).</summary>
    public double RestoreAtFreePercent { get; set; } = 25;

    /// <summary>
    /// Below this share free (or while the index is shed) retention runs on <see cref="ReliefInterval"/> instead of daily, so
    /// a day of intake can never outgrow the database between runs again.
    /// </summary>
    public double PressureBelowFreePercent { get; set; } = 40;

    /// <summary>Retention cadence while the index is shed, so pruning continues in small runs until there is room.</summary>
    public TimeSpan ReliefInterval { get; set; } = TimeSpan.FromMinutes(15);
}

public enum IndexSheddingAction
{
    None,
    Shed,
    Restore
}

public sealed record IndexSheddingStatus(
    string Index,
    bool Present,
    IndexSheddingAction LastAction,
    double? FreePercent,
    double FreedMb,
    DateTimeOffset? At,
    string? LastError);

/// <summary>
/// Quota relief by index shedding. At the size quota even deletes fail, so retention cannot free space. Dropping the one
/// optional raw intake index (ix_raw_intake_received) returns a few MB, enough for retention to prune in small batches;
/// the index comes back once the database is at least <see cref="IndexSheddingOptions.RestoreAtFreePercent"/> free.
/// Idempotent: every decision is made from the database's current usage and whether the index exists.
/// </summary>
public sealed class RawIntakeIndexShedder(
    ITwinStore store,
    IRawIntakeIndexMaintenance index,
    MaintenanceLock maintenance,
    IOptions<IndexSheddingOptions> options,
    TimeProvider timeProvider)
{
    private IndexSheddingStatus? _status;

    public IndexSheddingStatus Status => _status ?? new IndexSheddingStatus(index.IndexName, true, IndexSheddingAction.None, null, 0, null, null);

    /// <summary>True while the index is shed: retention should run on the short relief cadence.</summary>
    public bool Relieving => _status is { Present: false };

    /// <summary>True while relieving or while free space is under the pressure threshold: retention runs on the short cadence.</summary>
    public bool UnderPressure => Relieving || _status is { FreePercent: { } free } && free < options.Value.PressureBelowFreePercent;

    public static IndexSheddingAction Decide(DatabaseUsage usage, bool present, IndexSheddingOptions options)
    {
        if (!options.Enabled || usage.MaxMb <= 0)
        {
            // Unknown cap (local SQL Server, tests): there is nothing to relieve, so the index belongs there.
            return present ? IndexSheddingAction.None : IndexSheddingAction.Restore;
        }
        var free = FreePercent(usage);
        if (present && free < options.ShedBelowFreePercent)
        {
            return IndexSheddingAction.Shed;
        }
        return !present && free >= options.RestoreAtFreePercent ? IndexSheddingAction.Restore : IndexSheddingAction.None;
    }

    public static double FreePercent(DatabaseUsage usage)
        => usage.MaxMb <= 0 ? 100 : Math.Round(Math.Max(0, usage.MaxMb - usage.UsedMb) / usage.MaxMb * 100, 2);

    /// <summary>Sheds or restores the index as the database's free space requires; skipped while other maintenance runs.</summary>
    public async Task<IndexSheddingStatus> EvaluateAsync(CancellationToken ct)
    {
        using var held = await maintenance.TryEnterAsync("index-shedding", TimeSpan.Zero, ct);
        if (held is null)
        {
            return Status;
        }
        var usage = await store.GetDatabaseUsageAsync(ct);
        var present = await index.ExistsAsync(ct);
        var action = Decide(usage, present, options.Value);
        var freed = 0d;
        try
        {
            if (action == IndexSheddingAction.Shed)
            {
                freed = await index.DropAsync(ct);
                present = false;
            }
            else if (action == IndexSheddingAction.Restore)
            {
                await index.CreateAsync(ct);
                present = true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return _status = new IndexSheddingStatus(index.IndexName, present, action, FreePercent(usage), 0, timeProvider.GetUtcNow(),
                $"{ex.GetType().Name}: {ex.GetBaseException().Message}");
        }
        var last = action == IndexSheddingAction.None ? _status?.LastAction ?? IndexSheddingAction.None : action;
        var lastFreed = action == IndexSheddingAction.Shed ? freed : _status?.FreedMb ?? 0;
        return _status = new IndexSheddingStatus(index.IndexName, present, last, FreePercent(usage), lastFreed, timeProvider.GetUtcNow(), null);
    }
}

public static partial class RawIntakeIndexSheddingStartup
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup index shedding: {Action} {Index} at {FreePercent}% free (freed {FreedMb} MB); present: {Present}; error: {Error}")]
    private static partial void LogStatus(ILogger logger, IndexSheddingAction action, string index, double? freePercent, double freedMb, bool present, string? error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup index shedding check failed; the retention worker checks again")]
    private static partial void LogFailed(ILogger logger, Exception ex);

    /// <summary>Runs one shedding decision before the host starts. Never fails startup: the retention worker checks again.</summary>
    public static async Task ShedOrRestoreRawIntakeIndexAsync(this IServiceProvider services, ILogger logger, CancellationToken ct = default)
    {
        try
        {
            var status = await services.GetRequiredService<RawIntakeIndexShedder>().EvaluateAsync(ct);
            if (status.LastAction != IndexSheddingAction.None || status.LastError is not null)
            {
                LogStatus(logger, status.LastAction, status.Index, status.FreePercent, status.FreedMb, status.Present, status.LastError);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(logger, ex);
        }
    }
}
