using System.Text.Json;
using System.Runtime.CompilerServices;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Projections;
using Microsoft.EntityFrameworkCore;

namespace DigitalTwin.Persistence;

/// <summary>Journal archiving support: day discovery, streaming a day out, and compacting what the archive now holds.</summary>
public sealed partial class EfTwinStore
{
    // Small batches with low deadlock priority and a breather in between: live intake keeps writing the journal meanwhile.
    private const int CompactionBatch = 500;
    private const int StreamChunk = 500;
    private static readonly TimeSpan CompactionPause = TimeSpan.FromMilliseconds(250);

    /// <summary>Index statistics refreshed after large compactions (all narrow; none is the clustered index).</summary>
    public static readonly string[] JournalStatistics =
        [TwinDbContext.OccurredAtIndexName, TwinDbContext.TypeTimeIndexName, TwinDbContext.RecentJournalIndexName, TwinDbContext.StateAsOfIndexName];
    private const int StatisticsSamplePercent = 10;
    private static readonly TimeSpan StatisticsTimeout = TimeSpan.FromSeconds(60);

    public async Task<IReadOnlyList<DateOnly>> GetJournalDaysAsync(DateTimeOffset from, DateTimeOffset before, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
        if (db.Database.IsSqlite())
        {
            var times = await db.ObservedEvents.AsNoTracking().Select(e => e.OccurredAt).ToListAsync(ct);
            return times.Where(t => t >= from && t < before).Select(JournalArchiveFormat.DayOf).Distinct().Order().ToList();
        }

        // One index seek per day on OccurredAt, instead of a DISTINCT over the whole journal.
        var days = new List<DateOnly>();
        var cursor = from;
        while (cursor < before)
        {
            var next = await db.ObservedEvents.AsNoTracking().Where(e => e.OccurredAt >= cursor && e.OccurredAt < before)
                .MinAsync(e => (DateTimeOffset?)e.OccurredAt, ct);
            if (next is null)
            {
                break;
            }
            var day = JournalArchiveFormat.DayOf(next.Value);
            days.Add(day);
            cursor = JournalArchiveFormat.StartOf(day.AddDays(1));
        }
        return days;
    }

    public async IAsyncEnumerable<ObservedEvent> StreamJournalAsync(DateTimeOffset from, DateTimeOffset until, IReadOnlySet<long>? skip,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(10));
        if (db.Database.IsSqlite())
        {
            var all = await db.ObservedEvents.AsNoTracking().ToListAsync(ct);
            foreach (var ev in all.Where(e => e.OccurredAt >= from && e.OccurredAt < until && skip?.Contains(e.Id) != true).OrderBy(e => e.OccurredAt).ThenBy(e => e.Id))
            {
                yield return ev;
            }
            yield break;
        }
        // One long query (key lookups for every payload, in occurrence order) outlived any timeout on a busy Basic tier:
        // read the ids from the narrow OccurredAt index first, then fetch rows in short chunks by clustered key.
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
        var ids = await db.ObservedEvents.AsNoTracking().Where(e => e.OccurredAt >= from && e.OccurredAt < until)
            .OrderBy(e => e.OccurredAt).ThenBy(e => e.Id).Select(e => e.Id).ToListAsync(ct);
        if (skip is { Count: > 0 })
        {
            ids = ids.Where(id => !skip.Contains(id)).ToList();
        }
        var sql = "SELECT e.* FROM " + JournalTable(db) + " e JOIN OPENJSON({0}) WITH (Id bigint '$') j ON e.Id = j.Id";
        foreach (var chunk in ids.Chunk(StreamChunk))
        {
            var rows = await db.ObservedEvents.FromSqlRaw(sql, JsonSerializer.Serialize(chunk)).AsNoTracking().ToDictionaryAsync(e => e.Id, ct);
            foreach (var id in chunk)
            {
                if (rows.TryGetValue(id, out var ev))
                {
                    yield return ev;
                }
            }
        }
    }

    public async Task<JournalCompaction> CompactJournalAsync(DateTimeOffset from, DateTimeOffset until, JournalKeepRule keep, CancellationToken ct)
    {
        var start = from;
        var end = until;
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        if (db.Database.IsSqlite())
        {
            return await CompactInMemoryAsync(db, start, end, keep, ct);
        }

        var table = JournalTable(db);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY LOW", ct);
        // Superseded: a newer observation of the same subject before the end of the day exists, so no fold at or after
        // the end of the day can pick this row (ties at the newest instant are all kept; the fold breaks them by key).
        // A DELETE TOP with that EXISTS scanned the whole clustered index (payloads in-row) once per batch on a Basic
        // tier: pick the ids from the narrow (EventType, SubjectType, SubjectId, OccurredAt) index, then delete by key.
        // A rebuild compacts the whole shadow history at once; on the Basic tier with every stage mirrored this read takes
        // minutes while the database is saturated (ADR-058).
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(20));
        var supersededIds = new List<long>();
        await foreach (var subject in StateSubjectsAsync(db, end, inclusive: false, ct))
        {
            if (!string.Equals(subject[0].SubjectType, StateKinds.Drift.Name, StringComparison.OrdinalIgnoreCase))
            {
                var newest = subject[^1].OccurredAt;
                supersededIds.AddRange(subject.Where(k => k.OccurredAt < newest).Select(k => k.Id));
            }
        }
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        var deleteSql = "DELETE e FROM " + table + " e JOIN OPENJSON({0}) WITH (Id bigint '$') j ON e.Id = j.Id OPTION (LOOP JOIN)";
        var superseded = 0;
        foreach (var chunk in supersededIds.Chunk(CompactionBatch))
        {
            superseded += await db.Database.ExecuteSqlRawAsync(deleteSql, [JsonSerializer.Serialize(chunk)], ct);
            await Task.Delay(CompactionPause, ct);
        }
        // Lifecycle rows the archive now holds. A DELETE TOP with the keep rule in its WHERE clause needs ChainId and Outcome
        // for every row of the day, which the plan answered by scanning the clustered index (payloads in-row): on S0 that
        // pinned data IO at 100% and hit the 5 minute timeout, so retention failed and started over on every restart
        // (cmdemo1-digitaltwin journal retention, Nov 30). Pick the ids from the narrow (EventType, OccurredAt) index
        // instead, decide by event type, fetch only undecided rows by clustered key, then delete by key.
        // The hint keeps the plan on the narrow index: it covers (EventType, OccurredAt, Id), so no payload page is read.
        // ADR-058: one UTC day per query. A rebuild compacts from the start of history, and a single scan of every day timed
        // out at 5 minutes on a saturated Basic database (uat Deployments-61167).
        var candidateSql = "SELECT e.* FROM " + table + " e WITH (INDEX(" + TwinDbContext.TypeTimeIndexName + ")) " +
                           "WHERE e.EventType <> {0} AND e.OccurredAt >= {1} AND e.OccurredAt < {2}";
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(15));
        var candidates = new List<LifecycleCandidate>();
        foreach (var (dayStart, dayEnd) in await CompactionDaysAsync(db, table, start, end, ct))
        {
            candidates.AddRange(await db.ObservedEvents.FromSqlRaw(candidateSql, StateKinds.EventType, dayStart, dayEnd).AsNoTracking()
                .Select(e => new LifecycleCandidate(e.Id, e.OccurredAt, e.EventType)).ToListAsync(ct));
        }
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        var removable = await RemovableLifecycleAsync(db, candidates, keep, ct);
        var lifecycle = 0;
        foreach (var chunk in removable.Select(r => r.Id).Chunk(CompactionBatch))
        {
            lifecycle += await db.Database.ExecuteSqlRawAsync(deleteSql, [JsonSerializer.Serialize(chunk)], ct);
            await Task.Delay(CompactionPause, ct);
        }
        return new JournalCompaction(superseded, lifecycle);
    }

    /// <summary>
    /// Day windows covering [start, end) from the earliest lifecycle row (a seek on the (EventType, OccurredAt) index), so a
    /// compaction from <see cref="DateTimeOffset.MinValue"/> does not walk empty days.
    /// </summary>
    private static async Task<List<(DateTimeOffset Start, DateTimeOffset End)>> CompactionDaysAsync(TwinDbContext db, string table, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var earliestSql = "SELECT MIN(e.OccurredAt) AS [Value] FROM " + table + " e WITH (INDEX(" + TwinDbContext.TypeTimeIndexName + ")) " +
                          "WHERE e.EventType <> {0} AND e.OccurredAt >= {1} AND e.OccurredAt < {2}";
        var earliest = (await db.Database.SqlQueryRaw<DateTimeOffset?>(earliestSql, StateKinds.EventType, start, end).ToListAsync(ct)).FirstOrDefault();
        var days = new List<(DateTimeOffset, DateTimeOffset)>();
        if (earliest is null)
        {
            return days;
        }
        var from = new DateTimeOffset(earliest.Value.UtcDateTime.Date, TimeSpan.Zero);
        while (from < end)
        {
            var next = from.AddDays(1);
            days.Add((from < start ? start : from, next < end ? next : end));
            from = next;
        }
        return days;
    }

    /// <summary>"<paramref name="keep"/> keeps this lifecycle row" as SQL; its values are appended to <paramref name="parameters"/>.</summary>
    private static string KeptLifecycleSql(JournalKeepRule keep, List<object> parameters)
    {
        string Value(object value)
        {
            parameters.Add(value);
            return "{" + (parameters.Count - 1) + "}";
        }
        string In(IReadOnlyList<string> values) => values.Count == 0 ? "(NULL)" : "(" + string.Join(", ", values.Select(Value)) + ")";
        return "((ChainId IS NOT NULL AND (EventType IN " + In(keep.Always) + " OR (EventType IN " + In(keep.FailuresOnly) + " AND Outcome = " +
               Value((int)EventOutcome.Failure) + "))) OR EventType IN " + In(keep.Unconditional) + ")";
    }

    public async Task<IReadOnlyList<DateOnly>> GetCompactableJournalDaysAsync(DateTimeOffset before, JournalKeepRule keep, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
        var lifecycle = db.ObservedEvents.AsNoTracking().Where(e => e.EventType != StateKinds.EventType);
        if (db.Database.IsSqlite())
        {
            var rows = await lifecycle.ToListAsync(ct);
            return rows.Where(e => e.OccurredAt < before && !keep.Keeps(e)).Select(e => JournalArchiveFormat.DayOf(e.OccurredAt)).Distinct().Order().ToList();
        }

        // Rows that arrived after their day was archived: only lifecycle events can (old source timestamps from backfills).
        // Reading ChainId and Outcome for every lifecycle row before the boundary meant a key lookup per row or a scan of the
        // clustered index (payloads in-row), which outlived the 5 minute timeout on a Basic tier. So read (Id, EventType,
        // OccurredAt) from the narrow (EventType, OccurredAt) index first: the event type alone decides most rows, and only
        // rows whose day is still undecided are fetched by clustered key, in short chunks, for their chain and outcome.
        var candidates = await lifecycle.Where(e => e.OccurredAt < before)
            .Select(e => new LifecycleCandidate(e.Id, e.OccurredAt, e.EventType)).ToListAsync(ct);
        var days = new SortedSet<DateOnly>();
        foreach (var row in await RemovableLifecycleAsync(db, candidates, keep, ct, stopAtFirstPerDay: true))
        {
            days.Add(JournalArchiveFormat.DayOf(row.OccurredAt));
        }
        return days.ToList();
    }

    private sealed record LifecycleCandidate(long Id, DateTimeOffset OccurredAt, string EventType);

    /// <summary>
    /// The lifecycle candidates the keep rule does not keep. The event type alone decides most rows; rows of types kept
    /// with a chain (or only on failure) are fetched by clustered key, in short chunks, for their chain and outcome. With
    /// <paramref name="stopAtFirstPerDay"/>, undecided rows of a day already known to have a removable row are skipped.
    /// </summary>
    private static async Task<List<LifecycleCandidate>> RemovableLifecycleAsync(
        TwinDbContext db, IReadOnlyList<LifecycleCandidate> candidates, JournalKeepRule keep, CancellationToken ct, bool stopAtFirstPerDay = false)
    {
        var removable = new List<LifecycleCandidate>();
        var undecided = new Dictionary<long, LifecycleCandidate>();
        foreach (var c in candidates.Where(c => !keep.Unconditional.Contains(c.EventType)))
        {
            if (keep.Always.Contains(c.EventType) || keep.FailuresOnly.Contains(c.EventType))
            {
                undecided[c.Id] = c;
            }
            else
            {
                removable.Add(c);
            }
        }
        // Lazy on purpose: a day decided by an earlier chunk skips its remaining undecided rows (fewer key lookups).
        var decidedDays = stopAtFirstPerDay ? removable.Select(r => JournalArchiveFormat.DayOf(r.OccurredAt)).ToHashSet() : [];
        var sql = "SELECT e.* FROM " + JournalTable(db) + " e JOIN OPENJSON({0}) WITH (Id bigint '$') j ON e.Id = j.Id";
        var toFetch = undecided.Values.Where(u => !decidedDays.Contains(JournalArchiveFormat.DayOf(u.OccurredAt))).Select(u => u.Id);
        foreach (var chunk in toFetch.Chunk(StreamChunk))
        {
            var rows = await db.ObservedEvents.FromSqlRaw(sql, JsonSerializer.Serialize(chunk)).AsNoTracking()
                .Select(e => new { e.Id, e.EventType, e.ChainId, e.Outcome }).ToListAsync(ct);
            foreach (var row in rows.Where(r => !keep.Keeps(new ObservedEvent { EventType = r.EventType, ChainId = r.ChainId, Outcome = r.Outcome })))
            {
                var candidate = undecided[row.Id];
                removable.Add(candidate);
                if (stopAtFirstPerDay)
                {
                    decidedDays.Add(JournalArchiveFormat.DayOf(candidate.OccurredAt));
                }
            }
        }
        return removable;
    }

    private static readonly TimeSpan ReorganizeTimeout = TimeSpan.FromMinutes(20);

    public async Task ReorganizeJournalAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!db.Database.IsSqlServer())
        {
            return;
        }
        var table = JournalTable(db);
        var indexes = await db.Database.SqlQueryRaw<string>(
            "SELECT i.name AS [Value] FROM sys.indexes i WHERE i.object_id = OBJECT_ID({0}) AND i.name IS NOT NULL ORDER BY i.index_id", table).ToListAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY LOW", ct);
        db.Database.SetCommandTimeout(ReorganizeTimeout);
        var failures = new List<string>();
        foreach (var name in indexes)
        {
            try
            {
                // Names come from sys.indexes for this table, never from input. REORGANIZE is online and commits as it goes.
                var sql = "ALTER INDEX [" + name.Replace("]", "]]", StringComparison.Ordinal) + "] ON " + table + " REORGANIZE WITH (LOB_COMPACTION = ON)";
                await db.Database.ExecuteSqlRawAsync(sql, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failures.Add($"{name}: {ex.GetBaseException().Message}");
            }
        }
        if (failures.Count > 0)
        {
            throw new InvalidOperationException("Reorganize failed for " + string.Join("; ", failures));
        }
    }

    public async Task RefreshJournalStatisticsAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!db.Database.IsSqlServer())
        {
            return;
        }
        // Only the narrow index statistics the day, retention and recent-events queries plan with, sampled: a full
        // UPDATE STATISTICS reads the 900 MB clustered index (payloads) and outlived the 5-minute timeout on S0 (Nov 30).
        // One statement per statistic, each on its own short timeout; a missing index is skipped, not an error.
        db.Database.SetCommandTimeout(StatisticsTimeout);
        var table = JournalTable(db);
        var present = await db.Database.SqlQueryRaw<string>(
            "SELECT s.name AS [Value] FROM sys.stats s WHERE s.object_id = OBJECT_ID({0})", table).ToListAsync(ct);
        var failures = new List<string>();
        foreach (var name in JournalStatistics.Where(present.Contains))
        {
            try
            {
                // Names come from the constant list above (and exist in sys.stats), never from input.
                var sql = "UPDATE STATISTICS " + table + " ([" + name + "]) WITH SAMPLE " + StatisticsSamplePercent + " PERCENT";
                await db.Database.ExecuteSqlRawAsync(sql, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failures.Add($"{name}: {ex.GetBaseException().Message}");
            }
        }
        if (failures.Count > 0)
        {
            throw new InvalidOperationException("Statistics refresh failed for " + string.Join("; ", failures));
        }
    }

    private static async Task<JournalCompaction> CompactInMemoryAsync(TwinDbContext db, DateTimeOffset start, DateTimeOffset end, JournalKeepRule keep, CancellationToken ct)
    {
        var all = await db.ObservedEvents.ToListAsync(ct);
        var state = all.Where(e => StateObservations.IsStateEvent(e) && e.SubjectType != StateKinds.Drift.Name && e.OccurredAt < end).ToList();
        var newest = state.GroupBy(e => (e.SubjectType, Subject: e.SubjectId.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.Max(e => e.OccurredAt));
        var superseded = state.Where(e => e.OccurredAt < newest[(e.SubjectType, e.SubjectId.ToUpperInvariant())]).ToList();
        var lifecycle = all.Where(e => !StateObservations.IsStateEvent(e) && e.OccurredAt >= start && e.OccurredAt < end && !keep.Keeps(e)).ToList();
        db.ObservedEvents.RemoveRange(superseded.Concat(lifecycle));
        await db.SaveChangesAsync(ct);
        return new JournalCompaction(superseded.Count, lifecycle.Count);
    }
}
