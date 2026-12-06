using System.Runtime.CompilerServices;
using DigitalTwin.Application.Services;
using DigitalTwin.Core.ChangeChains;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Projections;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Application.Intake;

public sealed class JournalRetentionOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Days of journal kept whole in SQL (ADR-035): two weeks of every event for investigations.</summary>
    public int Days { get; set; } = 14;

    /// <summary>
    /// Size budget for the journal table: while it is larger, the oldest complete days are archived early (never today).
    /// At current volume this, not <see cref="Days"/>, decides how much stays in SQL, like the raw intake budget.
    /// </summary>
    public double MaxJournalMb { get; set; } = 250;

    /// <summary>
    /// Most not-yet-archived days a scheduled run archives and compacts. Each day reads and deletes tens of thousands of
    /// rows, which holds an S0 database at full IO for many minutes: a multi-day backlog is spread over runs
    /// <see cref="BacklogInterval"/> apart instead of saturating the database for an hour. Runs with an explicit age
    /// (the admin endpoint) are an operator's choice and are not capped.
    /// </summary>
    public int MaxDaysPerRun { get; set; } = 1;

    /// <summary>
    /// Most archived days a scheduled run merges again for rows that arrived late (polls re-deliver events compaction
    /// removed, so most recent days have a few). A separate budget: late days must never starve the backlog, and the
    /// ones left over wait for the next run without shortening the cadence (they do not move the archived-through mark).
    /// </summary>
    public int MaxLateDaysPerRun { get; set; } = 2;

    /// <summary>How soon the next run starts while a capped run left days behind (instead of the daily interval).</summary>
    public TimeSpan BacklogInterval { get; init; } = TimeSpan.FromHours(3);

    /// <summary>Rows a run must remove before it refreshes the journal's index statistics.</summary>
    public int StatisticsRefreshThreshold { get; set; } = 1000;
}

/// <summary><paramref name="FetchedFromSql"/>: rows read out of SQL for the day file (rows already in it are not read again).</summary>
public sealed record JournalRetentionDay(DateOnly Day, int Archived, int FetchedFromSql, int CheckpointSubjects, int SupersededStateRemoved, int LifecycleRemoved, string Reason);

public sealed record JournalRetentionReport(
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    string Archive,
    string? Skipped,
    IReadOnlyList<JournalRetentionDay> Days,
    double JournalMbBefore,
    double JournalMbAfter,
    bool Backlog = false,
    string? StatisticsError = null,
    DateTimeOffset? ArchivedThroughBefore = null,
    DateTimeOffset? ArchivedThroughAfter = null,
    DateTimeOffset? Target = null,
    JournalReorganizeResult? Reorganize = null);

/// <summary>ADR-067: page compaction of the journal's indexes after an operator run (rows deleted by compaction leave half-empty pages).</summary>
public sealed record JournalReorganizeResult(double JournalMbBefore, double JournalMbAfter, string? Error);

/// <summary>An operator's run (ADR-067): <paramref name="MaxDays"/> caps the backlog days it archives (1 = one day per call).</summary>
public sealed record JournalRetentionRequest(double? OlderThanDays = null, int? MaxDays = null, bool Reorganize = false)
{
    public static readonly JournalRetentionRequest Scheduled = new();
}

/// <summary>
/// Moves whole UTC days of the event journal into the archive (one file per day of occurrence, merged with any earlier
/// file, read back and checked), writes the day's end-of-day state checkpoint, then compacts SQL: state observations a
/// newer one supersedes are removed (drift history stays whole), and lifecycle events leave unless change chains, DORA
/// or config views read them. Time travel into archived days folds the checkpoint and day files (ADR-035).
/// </summary>
public sealed class JournalRetentionService(
    ITwinStore store,
    IJournalArchive archive,
    MaintenanceLock maintenance,
    TwinTimeTravel timeTravel,
    IOptions<JournalRetentionOptions> options,
    TimeProvider timeProvider)
{
    /// <summary>Lifecycle events SQL keeps after archiving (chain signals, config changes).</summary>
    public static readonly JournalKeepRule Keep = new(
        Always: ChangeChainSignals.EventTypes.Where(t => t is not "dev.cdevents.taskRun.finished" and not "dev.cdevents.build.finished").ToList(),
        FailuresOnly: ["dev.cdevents.taskRun.finished", "dev.cdevents.build.finished"],
        Unconditional: TwinQueryService.ConfigChangeEventTypes);

    private readonly Lock _lock = new();
    private Task<JournalRetentionReport>? _current;

    public JournalRetentionReport? LastReport { get; private set; }

    public string? LastError { get; private set; }

    public bool Running => _current is { IsCompleted: false };

    /// <summary>What the running pass is doing (day and step), so a long run on a busy tier can be followed.</summary>
    public string? Progress { get; private set; }

    /// <summary>Starts a run (or joins the running one), detached from callers: an HTTP timeout never cancels it.</summary>
    public Task<JournalRetentionReport> StartOrJoin(double? olderThanDays) => StartOrJoin(new JournalRetentionRequest(olderThanDays));

    /// <summary>Starts a run (or joins the running one, whatever it was asked for), detached from callers.</summary>
    public Task<JournalRetentionReport> StartOrJoin(JournalRetentionRequest request)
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
                    var report = await RunAsync(request, CancellationToken.None);
                    LastError = null;
                    return report;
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

    public Task<JournalRetentionReport> RunAsync(double? olderThanDays, CancellationToken ct) => RunAsync(new JournalRetentionRequest(olderThanDays), ct);

    private async Task<JournalRetentionReport> RunAsync(JournalRetentionRequest request, CancellationToken ct)
    {
        var olderThanDays = request.OlderThanDays;
        var startedAt = timeProvider.GetUtcNow();
        var sizeBefore = await JournalMbAsync(ct);
        JournalRetentionReport Done(string? skipped, IReadOnlyList<JournalRetentionDay> days, double sizeAfter, bool backlog = false, string? statisticsError = null)
            => LastReport = new JournalRetentionReport(startedAt, timeProvider.GetUtcNow(), archive.Location, skipped, days, sizeBefore, sizeAfter, backlog, statisticsError);

        if (!archive.IsEnabled)
        {
            return Done("no archive configured: the journal is kept whole in SQL", [], sizeBefore);
        }
        using var held = await maintenance.TryEnterAsync("journal-retention", TimeSpan.Zero, ct);
        if (held is null)
        {
            // Nothing was looked at: come back on the short cadence rather than a day later.
            return Done($"{maintenance.Holder} is running", [], sizeBefore, backlog: true);
        }

        var meta = await archive.ReadMetaAsync(ct) ?? new JournalArchiveMeta(await store.GetStateHistoryStartAsync(ct));
        var results = new List<JournalRetentionDay>();
        var backlog = false;
        string? statisticsError;
        DateTimeOffset? throughBefore;
        DateTimeOffset target;
        JournalReorganizeResult? reorganized = null;
        try
        {
            var archived = (await archive.ListDaysAsync(ct)).ToHashSet();
            var through = meta.ArchivedThrough ?? (archived.Count > 0 ? JournalArchiveFormat.StartOf(archived.Max().AddDays(1)) : DateTimeOffset.MinValue);
            throughBefore = through == DateTimeOffset.MinValue ? null : through;
            (target, var reason) = await TargetAsync(startedAt, olderThanDays, ct);
            var run = new RunState(results, archived, BacklogCap(request), LateCap(request));

            // The day the mark falls in is left to the main pass when it runs: it merges that day again anyway (one pass, not two).
            DateOnly? mainStartsAt = target > through && through != DateTimeOffset.MinValue ? JournalArchiveFormat.DayOf(through) : null;
            await ArchiveLateDaysAsync(run, through, mainStartsAt, ct);
            if (target > through)
            {
                var reached = await ArchiveBacklogAsync(run, through, target, reason, ct);
                backlog = reached < target;
                // The mark only moves forward (ADR-067): a run that found nothing past it leaves it where it was.
                meta = meta with { ArchivedThrough = reached > through ? reached : through };
            }
            if (meta.HistoryStart is not null || meta.ArchivedThrough is not null)
            {
                await archive.WriteMetaAsync(meta, ct);
            }
            statisticsError = await RefreshStatisticsAsync(results, ct);
            if (request.Reorganize)
            {
                reorganized = await ReorganizeAsync(ct);
            }
        }
        finally
        {
            Progress = null;
            timeTravel.InvalidateArchive();
        }
        return LastReport = Done(null, results, await JournalMbAsync(ct), backlog, statisticsError) with
        {
            ArchivedThroughBefore = throughBefore,
            ArchivedThroughAfter = meta.ArchivedThrough,
            Target = target,
            Reorganize = reorganized
        };
    }

    /// <summary>Backlog days a run may archive: scheduled runs the configured cap, explicit ages all, or the operator's MaxDays.</summary>
    private int BacklogCap(JournalRetentionRequest request) => request switch
    {
        { MaxDays: { } max } => Math.Max(1, max),
        { OlderThanDays: null } => Math.Max(1, options.Value.MaxDaysPerRun),
        _ => int.MaxValue
    };

    private int LateCap(JournalRetentionRequest request)
        => request.MaxDays is not null || request.OlderThanDays is null ? Math.Max(0, options.Value.MaxLateDaysPerRun) : int.MaxValue;

    /// <summary>
    /// ADR-067: compaction deletes most rows of a day but SQL Server keeps their pages, so the table's used pages stay near
    /// their peak. Reorganizing the indexes (online, interruptible; finished work is kept) gives the pages back. Never fatal.
    /// </summary>
    private async Task<JournalReorganizeResult> ReorganizeAsync(CancellationToken ct)
    {
        Progress = "reorganizing the journal's indexes";
        var before = await JournalMbAsync(ct);
        string? error = null;
        try
        {
            await store.ReorganizeJournalAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            error = $"{ex.GetType().Name}: {ex.GetBaseException().Message}";
        }
        return new JournalReorganizeResult(before, await JournalMbAsync(ct), error);
    }

    /// <summary>One run's results, archived days, and its day budgets (backlog, late).</summary>
    private sealed record RunState(List<JournalRetentionDay> Results, HashSet<DateOnly> Archived, int MaxDays, int MaxLateDays);

    /// <summary>
    /// Age keeps whole days; over the size budget everything but the last hour goes (the day it ends in is merged again by
    /// the next run), so a single busy day cannot hold the database above budget until midnight.
    /// </summary>
    private async Task<(DateTimeOffset Target, string Reason)> TargetAsync(DateTimeOffset startedAt, double? olderThanDays, CancellationToken ct)
    {
        if (olderThanDays is not null)
        {
            return (startedAt.AddDays(-olderThanDays.Value), "age");
        }
        if (await JournalMbAsync(ct) > options.Value.MaxJournalMb)
        {
            return (startedAt - RecentKeptWhole, "size");
        }
        return (JournalArchiveFormat.StartOf(JournalArchiveFormat.DayOf(startedAt.AddDays(-options.Value.Days))), "age");
    }

    /// <summary>Rows that arrived after their day was archived (backfilled lifecycle events with old timestamps).</summary>
    private async Task ArchiveLateDaysAsync(RunState run, DateTimeOffset through, DateOnly? leftToMainPass, CancellationToken ct)
    {
        Progress = "looking for rows that arrived after their day was archived";
        foreach (var day in (await store.GetCompactableJournalDaysAsync(through, Keep, ct)).Where(d => d != leftToMainPass).Take(run.MaxLateDays))
        {
            run.Results.Add(await ArchiveAsync(day, through, run.Archived.Contains(day), "late", ct));
            run.Archived.Add(day);
        }
    }

    /// <summary>
    /// Archives the days in [the day of <paramref name="through"/>, <paramref name="target"/>), at most
    /// <see cref="JournalRetentionOptions.MaxDaysPerRun"/> on a scheduled run. Returns how far it got: the target, or the
    /// start of the first day left over (the next run resumes there; always before the target).
    /// </summary>
    private async Task<DateTimeOffset> ArchiveBacklogAsync(RunState run, DateTimeOffset through, DateTimeOffset target, string reason, CancellationToken ct)
    {
        var from = through == DateTimeOffset.MinValue ? through : JournalArchiveFormat.StartOf(JournalArchiveFormat.DayOf(through));
        // Only days from the mark's own day on: an earlier day here is a late day, and archiving it as the backlog would
        // leave the mark where it was on every run (uat, Nov 25–Dec 6, 2026: ADR-067).
        var firstDay = from == DateTimeOffset.MinValue ? DateOnly.MinValue : JournalArchiveFormat.DayOf(from);
        var days = (await store.GetJournalDaysAsync(from, target, ct)).Where(d => d >= firstDay).ToList();
        var max = run.MaxDays;
        foreach (var day in days.Take(max))
        {
            run.Results.Add(await ArchiveAsync(day, target, run.Archived.Contains(day), reason, ct));
            run.Archived.Add(day);
        }
        if (days.Count <= max)
        {
            return target;
        }
        var next = JournalArchiveFormat.StartOf(days[max]);
        return next < target ? next : target;
    }

    /// <summary>
    /// Once per run, after large compactions: the store refreshes only the narrow index statistics the day queries plan
    /// with, sampled and on a short timeout. On S0 a full refresh outlived the 5-minute timeout and held IO at 100% for
    /// 15 minutes (Nov 30), failing the run after the archive and compaction had already succeeded. A failed refresh is
    /// reported, never fatal: auto-update statistics (asynchronous) catches up.
    /// </summary>
    private async Task<string?> RefreshStatisticsAsync(IReadOnlyList<JournalRetentionDay> days, CancellationToken ct)
    {
        if (days.Sum(d => d.SupersededStateRemoved + d.LifecycleRemoved) <= options.Value.StatisticsRefreshThreshold)
        {
            return null;
        }
        Progress = "refreshing index statistics";
        try
        {
            await store.RefreshJournalStatisticsAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return $"{ex.GetType().Name}: {ex.GetBaseException().Message}";
        }
    }

    /// <summary>How much of the newest journal stays whole in SQL even when the size budget forces archiving.</summary>
    public static readonly TimeSpan RecentKeptWhole = TimeSpan.FromHours(1);

    /// <summary>Archives what occurred on <paramref name="day"/> before <paramref name="until"/>, checkpoints it, then compacts SQL.</summary>
    private async Task<JournalRetentionDay> ArchiveAsync(DateOnly day, DateTimeOffset until, bool alreadyArchived, string reason, CancellationToken ct)
    {
        var start = JournalArchiveFormat.StartOf(day);
        var end = JournalArchiveFormat.StartOf(day.AddDays(1));
        if (until < end)
        {
            end = until;
        }

        var label = $"{day:yyyy-MM-dd} ({reason})";
        var fromSql = new HashSet<string>(StringComparer.Ordinal);
        var written = await archive.WriteDayAsync(day, MergedAsync(day, alreadyArchived, start, end, fromSql, label, ct), ct);
        Progress = $"{label}: verifying the day file";
        var check = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var ev in archive.ReadDayAsync(day, ct))
        {
            check.Add(ev.IdempotencyKey);
        }
        if (check.Count != written || !fromSql.IsSubsetOf(check))
        {
            throw new InvalidOperationException($"Journal archive verification failed for {day:yyyy-MM-dd}: wrote {written}, read back {check.Count}.");
        }

        // The fold input for "as of the end of what is archived": SQL still holds every subject's newest observation before it.
        Progress = $"{label}: writing the checkpoint";
        var checkpoint = await store.GetLatestStateEventsAsync(end.AddTicks(-1), ct);
        var subjects = await archive.WriteCheckpointAsync(day, checkpoint.ToAsyncEnumerable(), ct);
        if (subjects != checkpoint.Count)
        {
            throw new InvalidOperationException($"Journal checkpoint verification failed for {day:yyyy-MM-dd}: wrote {subjects} of {checkpoint.Count}.");
        }

        Progress = $"{label}: compacting SQL";
        var compaction = await store.CompactJournalAsync(start, end, Keep, ct);
        return new JournalRetentionDay(day, written, fromSql.Count, subjects, compaction.SupersededStateRows, compaction.LifecycleRows, reason);
    }

    private async IAsyncEnumerable<ObservedEvent> MergedAsync(DateOnly day, bool alreadyArchived, DateTimeOffset start, DateTimeOffset end,
        HashSet<string> fromSql, string label, [EnumeratorCancellation] CancellationToken ct)
    {
        Progress = $"{label}: writing the day file";
        var archivedIds = new HashSet<long>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (alreadyArchived)
        {
            await foreach (var ev in archive.ReadDayAsync(day, ct))
            {
                archivedIds.Add(ev.Id);
                if (keys.Add(ev.IdempotencyKey))
                {
                    yield return ev;
                }
            }
        }
        // A day archived before (a late row, or a run interrupted before compaction finished) is not read out of SQL again.
        // One entry per idempotency key: polls re-deliver events compaction removed, and SQL takes them in again as new rows.
        await foreach (var ev in store.StreamJournalAsync(start, end, archivedIds, ct))
        {
            fromSql.Add(ev.IdempotencyKey);
            if (fromSql.Count % 1000 == 0)
            {
                Progress = $"{label}: writing the day file, {fromSql.Count} rows read from SQL";
            }
            if (keys.Add(ev.IdempotencyKey))
            {
                yield return ev;
            }
        }
    }

    private async Task<double> JournalMbAsync(CancellationToken ct)
        => (await store.GetDatabaseUsageAsync(ct)).LargestTablesMb.GetValueOrDefault("dbo.ObservedEvents");
}
