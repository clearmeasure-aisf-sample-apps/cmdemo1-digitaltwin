using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using DigitalTwin.Application.Intake;
using DigitalTwin.Application.Services;
using DigitalTwin.Application.Workers;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Projections;
using DigitalTwin.Core.ReliabilityAndDrift;
using DigitalTwin.Core.Work;
using DigitalTwin.Persistence;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Tracking;
using Xunit;
using F = DigitalTwin.Tests.Infrastructure.TwinStateFixtures;

namespace DigitalTwin.Tests;

[Collection(SqlServerTests.Name)]
public sealed class JournalArchiveTests(SqlServerFixture sql) : IDisposable
{
    private static readonly DateTimeOffset Day1 = new(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Day2 = Day1.AddDays(1);
    private static readonly DateTimeOffset Day3 = Day1.AddDays(2);
    private readonly string _archiveRoot = Path.Combine(Path.GetTempPath(), $"twin-journal-archive-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_archiveRoot))
        {
            Directory.Delete(_archiveRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ArchivingAndCompactingTheJournalKeepsEveryPointInTimeAnswer()
    {
        var clock = new ManualClock(Day1.AddHours(10));
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?>
        {
            ["Twin:Archive:Provider"] = "FileSystem",
            ["Twin:Archive:Path"] = _archiveRoot
        }, s => s.AddSingleton<TimeProvider>(clock));
        using var client = app.CreateAuthedClient();
        var state = app.Services.GetRequiredService<StateObservationPublisher>();
        var store = app.Services.GetRequiredService<ITwinStore>();

        async Task Observe(DateTimeOffset at, Func<Task> publish)
        {
            clock.Now = at;
            await app.Services.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ => publish()));
        }
        WorkItemSnapshot Item(string title) { var w = F.WorkItem(); w.Title = title; return w; }

        // Day 1: the work item changes twice, Azure has two resources, one drift finding appears.
        await Observe(Day1.AddHours(10), () => state.PublishAsync(StateKinds.WorkItem, [Item("v1")], EventSourceKind.GitHub, default));
        await Observe(Day1.AddHours(11), () => state.PublishSetAsync(StateKinds.AzureResource, "azure", [F.Resource("ca-a"), F.Resource("ca-b")], EventSourceKind.Azure, default));
        await Observe(Day1.AddHours(12), () => state.PublishSetAsync(StateKinds.Drift, "cmdemo1", [F.Drift()], EventSourceKind.Twin, default));
        await Observe(Day1.AddHours(14), () => state.PublishAsync(StateKinds.WorkItem, [Item("v2")], EventSourceKind.GitHub, default));
        // Day 2: the item changes again, one resource is deleted, the drift resolves.
        await Observe(Day2.AddHours(9), () => state.PublishAsync(StateKinds.WorkItem, [Item("v3")], EventSourceKind.GitHub, default));
        await Observe(Day2.AddHours(10), () => state.PublishSetAsync(StateKinds.AzureResource, "azure", [F.Resource("ca-a")], EventSourceKind.Azure, default));
        await Observe(Day2.AddHours(11), () => state.PublishSetAsync(StateKinds.Drift, "cmdemo1", Array.Empty<DriftFinding>(), EventSourceKind.Twin, default));
        // Day 3 (today): the item changes once more.
        await Observe(Day3.AddHours(8), () => state.PublishAsync(StateKinds.WorkItem, [Item("v4")], EventSourceKind.GitHub, default));

        // Lifecycle events: a failed build on a chain (kept for chain signals and DORA), a push (archived only).
        await store.AppendEventsIfNewAsync([Lifecycle("signal", "dev.cdevents.build.finished", Day1.AddHours(13), "sha:abc", EventOutcome.Failure), Lifecycle("push", "dev.cdevents.change.merged", Day1.AddHours(13), null, EventOutcome.Success)], default);
        clock.Now = Day3.AddHours(12);

        var instants = new[] { Day1.AddHours(10).AddMinutes(30), Day1.AddHours(13), Day1.AddHours(23), Day2.AddHours(9).AddMinutes(30), Day2.AddHours(12), Day3.AddHours(9) };
        var queries = app.Services.GetRequiredService<TwinQueryService>();
        var timeTravel = app.Services.GetRequiredService<TwinTimeTravel>();
        var before = new Dictionary<DateTimeOffset, string>();
        foreach (var at in instants)
        {
            before[at] = await AnswerAsync(queries, timeTravel, at);
        }
        var historyBefore = await timeTravel.GetHistoryStartAsync(default);
        var rowsBefore = await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents");

        var retention = app.Services.GetRequiredService<JournalRetentionService>();
        var report = await retention.RunAsync(olderThanDays: 0.5, default);

        Assert.Null(report.Skipped);
        Assert.Equal([DateOnly.FromDateTime(Day1.UtcDateTime), DateOnly.FromDateTime(Day2.UtcDateTime)], report.Days.Select(d => d.Day).Order());
        var archive = app.Services.GetRequiredService<IJournalArchive>();
        Assert.Equal(report.Days.Select(d => d.Day).Order(), await archive.ListDaysAsync(default));
        Assert.Equal(report.Days.Select(d => d.Day).Order(), await archive.ListCheckpointsAsync(default));
        Assert.True(report.Days.Sum(d => d.SupersededStateRemoved) >= 3);
        Assert.Equal(1, report.Days.Sum(d => d.LifecycleRemoved));
        Assert.True(await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents") < rowsBefore);
        Assert.Equal(1, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE IdempotencyKey = 'test:signal'"));
        Assert.Equal(0, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE IdempotencyKey = 'test:push'"));
        Assert.Equal(2, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE SubjectType = 'drift'"));
        // The work item keeps its newest observation as of the boundary (v3) and today's (v4).
        Assert.Equal(2, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE SubjectType = 'work-item'"));

        foreach (var at in instants)
        {
            Assert.Equal(before[at], await AnswerAsync(queries, timeTravel, at));
        }
        Assert.Equal(historyBefore, await timeTravel.GetHistoryStartAsync(default));
        var live = await ReadModelDump.DumpAsync(store);
        Assert.Equal(live, await ReadModelDump.DumpAsync((await timeTravel.ResolveAsync(clock.Now.AddTicks(-1), default)).Model));

        Assert.Empty((await retention.RunAsync(olderThanDays: 0.5, default)).Days);

        // Part of today (before 09:36) is archived; a newer observation then arrives and the open day is merged again.
        var partial = await retention.RunAsync(olderThanDays: 0.1, default);
        Assert.Equal(DateOnly.FromDateTime(Day3.UtcDateTime), Assert.Single(partial.Days).Day);
        foreach (var at in instants)
        {
            Assert.Equal(before[at], await AnswerAsync(queries, timeTravel, at));
        }
        await Observe(Day3.AddHours(11), () => state.PublishAsync(StateKinds.WorkItem, [Item("v5")], EventSourceKind.GitHub, default));
        clock.Now = Day3.AddHours(12);
        var afterV5 = Day3.AddHours(11).AddMinutes(30);
        var answerAfterV5 = await AnswerAsync(queries, timeTravel, afterV5);
        Assert.Single((await retention.RunAsync(olderThanDays: 0.01, default)).Days);
        Assert.Equal(answerAfterV5, await AnswerAsync(queries, timeTravel, afterV5));
        foreach (var at in instants)
        {
            Assert.Equal(before[at], await AnswerAsync(queries, timeTravel, at));
        }
        Assert.Equal(1, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE SubjectType = 'work-item'"));
        Assert.Equal(await ReadModelDump.DumpAsync(store), await ReadModelDump.DumpAsync((await timeTravel.ResolveAsync(clock.Now.AddTicks(-1), default)).Model));

        // A lifecycle event arriving late for an archived day is merged into its file.
        await store.AppendEventsIfNewAsync([Lifecycle("late", "dev.cdevents.change.merged", Day1.AddHours(15), null, EventOutcome.Success)], default);
        var late = await retention.RunAsync(olderThanDays: 0.01, default);
        var lateDay = Assert.Single(late.Days);
        Assert.Equal(("late", 1), (lateDay.Reason, lateDay.LifecycleRemoved));
        // Only the late row is read out of SQL; what the day file already holds is not fetched again.
        Assert.Equal(1, lateDay.FetchedFromSql);
        var day1File = await archive.ReadDayAsync(DateOnly.FromDateTime(Day1.UtcDateTime), default).Select(e => e.IdempotencyKey).ToListAsync();
        Assert.Contains("test:late", day1File);
        Assert.Contains("test:push", day1File);

        // A poll re-delivers an event compaction removed: SQL takes it in again as a new row. The day file keeps one entry
        // per key, and a journal fingerprint scoped to what compaction keeps does not see the re-delivery.
        var scope = new JournalCompactionScope((await archive.ReadMetaAsync(default))!.ArchivedThrough!.Value, JournalRetentionService.Keep);
        var scopedBefore = await store.GetJournalFingerprintAsync(clock.Now, scope, default);
        var wholeBefore = await store.GetJournalFingerprintAsync(clock.Now, null, default);
        await store.AppendEventsIfNewAsync([Lifecycle("push", "dev.cdevents.change.merged", Day1.AddHours(13), null, EventOutcome.Success)], default);
        Assert.Equal(1, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE IdempotencyKey = 'test:push'"));
        Assert.Equal(scopedBefore, await store.GetJournalFingerprintAsync(clock.Now, scope, default));
        Assert.NotEqual(wholeBefore, await store.GetJournalFingerprintAsync(clock.Now, null, default));

        var redelivered = Assert.Single((await retention.RunAsync(olderThanDays: 0.01, default)).Days);
        Assert.Equal(("late", 1), (redelivered.Reason, redelivered.LifecycleRemoved));
        Assert.Single(await archive.ReadDayAsync(DateOnly.FromDateTime(Day1.UtcDateTime), default).Where(e => e.IdempotencyKey == "test:push").ToListAsync());
    }

    [Fact]
    public async Task LateRowSearchFindsOnlyDaysWithRowsTheKeepRuleDoesNotKeep()
    {
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync());
        var store = app.Services.GetRequiredService<ITwinStore>();
        var keep = JournalRetentionService.Keep;
        var always = keep.Always[0];
        var failuresOnly = keep.FailuresOnly[0];
        var unconditional = keep.Unconditional[0];
        DateOnly D(int offset) => DateOnly.FromDateTime(Day1.AddDays(offset).UtcDateTime);

        await store.AppendEventsIfNewAsync(
        [
            Lifecycle("kept-failure", failuresOnly, Day1.AddHours(1), "chain-1", EventOutcome.Failure),
            Lifecycle("chain-success", failuresOnly, Day1.AddDays(1).AddHours(1), "chain-2", EventOutcome.Success),
            Lifecycle("config", unconditional, Day1.AddDays(2).AddHours(1), null, EventOutcome.Success),
            Lifecycle("plain", "twin.test.unlisted", Day1.AddDays(3).AddHours(1), null, EventOutcome.Success),
            Lifecycle("kept-chain", always, Day1.AddDays(4).AddHours(1), "chain-3", EventOutcome.Success),
            Lifecycle("no-chain", always, Day1.AddDays(5).AddHours(1), null, EventOutcome.Success),
            Lifecycle("after-boundary", "twin.test.unlisted", Day1.AddDays(7).AddHours(1), null, EventOutcome.Success)
        ], default);

        var days = await store.GetCompactableJournalDaysAsync(Day1.AddDays(7), keep, default);

        Assert.Equal([D(1), D(3), D(5)], days);
    }

    [Fact]
    public async Task CompactionRemovesExactlyTheLifecycleRowsTheKeepRuleDoesNotKeep()
    {
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync());
        var store = app.Services.GetRequiredService<ITwinStore>();
        var keep = JournalRetentionService.Keep;
        await store.AppendEventsIfNewAsync(
        [
            Lifecycle("kept-failure", keep.FailuresOnly[0], Day1.AddHours(1), "chain-1", EventOutcome.Failure),
            Lifecycle("chain-success", keep.FailuresOnly[0], Day1.AddHours(2), "chain-2", EventOutcome.Success),
            Lifecycle("config", keep.Unconditional[0], Day1.AddHours(3), null, EventOutcome.Success),
            Lifecycle("plain", "twin.test.unlisted", Day1.AddHours(4), null, EventOutcome.Success),
            Lifecycle("kept-chain", keep.Always[0], Day1.AddHours(5), "chain-3", EventOutcome.Success),
            Lifecycle("no-chain", keep.Always[0], Day1.AddHours(6), null, EventOutcome.Success),
            Lifecycle("chainless-failure", keep.FailuresOnly[0], Day1.AddHours(7), null, EventOutcome.Failure),
            Lifecycle("previous-day", "twin.test.unlisted", Day1.AddHours(-1), null, EventOutcome.Success),
            Lifecycle("next-day", "twin.test.unlisted", Day2.AddHours(1), null, EventOutcome.Success)
        ], default);
        // More than one delete batch (500) of plain rows.
        foreach (var batch in Enumerable.Range(0, 1100).Chunk(250))
        {
            await store.AppendEventsIfNewAsync(
                [.. batch.Select(i => Lifecycle($"bulk-{i}", "twin.test.unlisted", Day1.AddHours(8).AddSeconds(i), null, EventOutcome.Success))], default);
        }

        var compaction = await store.CompactJournalAsync(Day1, Day2, keep, default);

        Assert.Equal(1104, compaction.LifecycleRows);
        Assert.Equal(5, await app.ScalarAsync(
            "SELECT COUNT(*) FROM ObservedEvents WHERE IdempotencyKey IN ('test:kept-failure', 'test:config', 'test:kept-chain', 'test:previous-day', 'test:next-day')"));
        Assert.Equal(0, await app.ScalarAsync(
            "SELECT COUNT(*) FROM ObservedEvents WHERE IdempotencyKey IN ('test:chain-success', 'test:plain', 'test:no-chain', 'test:chainless-failure') OR IdempotencyKey LIKE 'test:bulk-%'"));
    }

    [Fact]
    public async Task OverTheSizeBudgetEverythingButTheLastHourIsArchived()
    {
        var clock = new ManualClock(Day1.AddHours(10));
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?>
        {
            ["Twin:Archive:Provider"] = "FileSystem",
            ["Twin:Archive:Path"] = _archiveRoot,
            ["Twin:JournalRetention:MaxJournalMb"] = "0"
        }, s => s.AddSingleton<TimeProvider>(clock));
        using var client = app.CreateAuthedClient();
        var state = app.Services.GetRequiredService<StateObservationPublisher>();
        foreach (var hour in new[] { 10, 11, 12 })
        {
            clock.Now = Day1.AddHours(hour);
            var item = F.WorkItem();
            item.Title = $"at {hour}";
            await app.Services.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
                state.PublishAsync(StateKinds.WorkItem, [item], EventSourceKind.GitHub, default)));
        }
        clock.Now = Day1.AddHours(12).AddMinutes(30);

        var report = await app.Services.GetRequiredService<JournalRetentionService>().RunAsync(olderThanDays: null, default);

        Assert.Equal("size", Assert.Single(report.Days).Reason);
        Assert.Equal(Day1.AddHours(11).AddMinutes(30), (await app.Services.GetRequiredService<IJournalArchive>().ReadMetaAsync(default))!.ArchivedThrough);
        // 10:00 is superseded by 11:00 before the boundary; 11:00 stays (newest before it) and 12:00 is in the kept hour.
        Assert.Equal(2, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE SubjectType = 'work-item'"));
    }

    [Fact]
    public async Task ScheduledRunsArchiveOneDayAtATimeAndResumeWhereTheyStopped()
    {
        var clock = new ManualClock(Day3.AddHours(12).AddMinutes(30));
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?>
        {
            ["Twin:Archive:Provider"] = "FileSystem",
            ["Twin:Archive:Path"] = _archiveRoot,
            ["Twin:JournalRetention:MaxJournalMb"] = "0"
        }, s => s.AddSingleton<TimeProvider>(clock).Configure<JournalRetentionOptions>(o => (o.MaxDaysPerRun, o.MaxLateDaysPerRun) = (1, 2)));
        var store = app.Services.GetRequiredService<ITwinStore>();
        var archive = app.Services.GetRequiredService<IJournalArchive>();
        var retention = app.Services.GetRequiredService<JournalRetentionService>();
        DateOnly D(DateTimeOffset at) => DateOnly.FromDateTime(at.UtcDateTime);
        await store.AppendEventsIfNewAsync(
        [
            Lifecycle("d1", "twin.test.unlisted", Day1.AddHours(1), null, EventOutcome.Success),
            Lifecycle("d2", "twin.test.unlisted", Day2.AddHours(1), null, EventOutcome.Success),
            Lifecycle("d3", "twin.test.unlisted", Day3.AddHours(1), null, EventOutcome.Success)
        ], default);

        // A three-day backlog on the size budget: one day per scheduled run, each resuming where the last one stopped.
        var first = await retention.RunAsync(olderThanDays: null, default);
        Assert.Equal(D(Day1), Assert.Single(first.Days).Day);
        Assert.True(first.Backlog);
        Assert.Equal(Day2, (await archive.ReadMetaAsync(default))!.ArchivedThrough);
        Assert.Equal(2, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE EventType = 'twin.test.unlisted'"));

        var second = await retention.RunAsync(olderThanDays: null, default);
        Assert.Equal(D(Day2), Assert.Single(second.Days).Day);
        Assert.True(second.Backlog);
        Assert.Equal(Day3, (await archive.ReadMetaAsync(default))!.ArchivedThrough);

        var third = await retention.RunAsync(olderThanDays: null, default);
        Assert.Equal(D(Day3), Assert.Single(third.Days).Day);
        Assert.False(third.Backlog);
        Assert.Equal(Day3.AddHours(11).AddMinutes(30), (await archive.ReadMetaAsync(default))!.ArchivedThrough);
        Assert.Equal(0, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE EventType = 'twin.test.unlisted'"));
        Assert.Equal([D(Day1), D(Day2), D(Day3)], await archive.ListDaysAsync(default));

        // Late rows on three archived days: two per run (their own budget); the one left over waits for the next run without
        // shortening the cadence, and the archived-through mark does not move for them.
        await store.AppendEventsIfNewAsync(
        [
            Lifecycle("late-1", "twin.test.unlisted", Day1.AddHours(5), null, EventOutcome.Success),
            Lifecycle("late-2", "twin.test.unlisted", Day2.AddHours(5), null, EventOutcome.Success),
            Lifecycle("late-3", "twin.test.unlisted", Day3.AddHours(5), null, EventOutcome.Success)
        ], default);
        var late = await retention.RunAsync(olderThanDays: null, default);
        Assert.Equal([(D(Day1), "late"), (D(Day2), "late")], late.Days.Select(d => (d.Day, d.Reason)));
        Assert.False(late.Backlog);
        Assert.Equal(Day3.AddHours(11).AddMinutes(30), (await archive.ReadMetaAsync(default))!.ArchivedThrough);
        var rest = await retention.RunAsync(olderThanDays: null, default);
        Assert.Equal(D(Day3), Assert.Single(rest.Days).Day);
        Assert.Equal(0, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE EventType = 'twin.test.unlisted'"));

        // Two hours later the mark (11:30) moves again: a late row on its own day is merged by that one main pass, not twice.
        clock.Now = Day3.AddHours(14).AddMinutes(30);
        await store.AppendEventsIfNewAsync(
        [
            Lifecycle("late-4", "twin.test.unlisted", Day3.AddHours(6), null, EventOutcome.Success),
            Lifecycle("d3-noon", "twin.test.unlisted", Day3.AddHours(12), null, EventOutcome.Success)
        ], default);
        var moved = await retention.RunAsync(olderThanDays: null, default);
        var movedDay = Assert.Single(moved.Days);
        Assert.Equal((D(Day3), "size", 2), (movedDay.Day, movedDay.Reason, movedDay.LifecycleRemoved));
        Assert.Equal(Day3.AddHours(13).AddMinutes(30), (await archive.ReadMetaAsync(default))!.ArchivedThrough);
    }

    [Fact]
    public async Task TheHostedPassReportsLeftOverDaysSoTheNextComesOnTheBacklogCadence()
    {
        var clock = new ManualClock(Day3.AddHours(12));
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?>
        {
            ["Twin:Archive:Provider"] = "FileSystem",
            ["Twin:Archive:Path"] = _archiveRoot,
            ["Twin:JournalRetention:MaxJournalMb"] = "0"
        }, s => s.AddSingleton<TimeProvider>(clock));
        await app.Services.GetRequiredService<ITwinStore>().AppendEventsIfNewAsync(
        [
            Lifecycle("d1", "twin.test.unlisted", Day1.AddHours(1), null, EventOutcome.Success),
            Lifecycle("d2", "twin.test.unlisted", Day2.AddHours(1), null, EventOutcome.Success)
        ], default);
        var hosted = app.Services.GetServices<IHostedService>().OfType<RawIntakeRetentionHostedService>().Single();

        Assert.True(await hosted.RunJournalRetentionAsync(default));
        Assert.False(await hosted.RunJournalRetentionAsync(default));
        Assert.Equal(0, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE EventType = 'twin.test.unlisted'"));
    }

    [Fact]
    public async Task LateRowsNeverStarveTheBacklog()
    {
        var clock = new ManualClock(Day3.AddHours(12).AddMinutes(30));
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?>
        {
            ["Twin:Archive:Provider"] = "FileSystem",
            ["Twin:Archive:Path"] = _archiveRoot,
            ["Twin:JournalRetention:MaxJournalMb"] = "0"
        }, s => s.AddSingleton<TimeProvider>(clock).Configure<JournalRetentionOptions>(o => (o.MaxDaysPerRun, o.MaxLateDaysPerRun) = (1, 2)));
        var store = app.Services.GetRequiredService<ITwinStore>();
        var archive = app.Services.GetRequiredService<IJournalArchive>();
        var retention = app.Services.GetRequiredService<JournalRetentionService>();
        DateOnly D(DateTimeOffset at) => DateOnly.FromDateTime(at.UtcDateTime);
        await store.AppendEventsIfNewAsync(
        [
            Lifecycle("d1", "twin.test.unlisted", Day1.AddHours(1), null, EventOutcome.Success),
            Lifecycle("d2", "twin.test.unlisted", Day2.AddHours(1), null, EventOutcome.Success),
            Lifecycle("d3", "twin.test.unlisted", Day3.AddHours(1), null, EventOutcome.Success)
        ], default);
        Assert.Equal(D(Day1), Assert.Single((await retention.RunAsync(olderThanDays: null, default)).Days).Day);

        // A poll re-delivers a removed Day 1 event before every run: the backlog still advances one day per run.
        await store.AppendEventsIfNewAsync([Lifecycle("redelivered-1", "twin.test.unlisted", Day1.AddHours(2), null, EventOutcome.Success)], default);
        var second = await retention.RunAsync(olderThanDays: null, default);
        Assert.Equal([(D(Day1), "late"), (D(Day2), "size")], second.Days.Select(d => (d.Day, d.Reason)));
        Assert.True(second.Backlog);
        Assert.Equal(Day3, (await archive.ReadMetaAsync(default))!.ArchivedThrough);

        await store.AppendEventsIfNewAsync([Lifecycle("redelivered-2", "twin.test.unlisted", Day1.AddHours(3), null, EventOutcome.Success)], default);
        var third = await retention.RunAsync(olderThanDays: null, default);
        Assert.Equal([(D(Day1), "late"), (D(Day3), "size")], third.Days.Select(d => (d.Day, d.Reason)));
        Assert.False(third.Backlog);
        Assert.Equal(Day3.AddHours(11).AddMinutes(30), (await archive.ReadMetaAsync(default))!.ArchivedThrough);
    }

    [Fact]
    public async Task AnOperatorRunArchivesOneDayPerCallAndReportsTheMark()
    {
        var clock = new ManualClock(Day3.AddHours(12).AddMinutes(30));
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?>
        {
            ["Twin:Archive:Provider"] = "FileSystem",
            ["Twin:Archive:Path"] = _archiveRoot,
            ["Twin:JournalRetention:MaxJournalMb"] = "0"
        }, s => s.AddSingleton<TimeProvider>(clock).Configure<JournalRetentionOptions>(o => o.MaxDaysPerRun = 5));
        var store = app.Services.GetRequiredService<ITwinStore>();
        var retention = app.Services.GetRequiredService<JournalRetentionService>();
        DateOnly D(DateTimeOffset at) => DateOnly.FromDateTime(at.UtcDateTime);
        await store.AppendEventsIfNewAsync(
        [
            Lifecycle("d1", "twin.test.unlisted", Day1.AddHours(1), null, EventOutcome.Success),
            Lifecycle("d2", "twin.test.unlisted", Day2.AddHours(1), null, EventOutcome.Success),
            Lifecycle("d3", "twin.test.unlisted", Day3.AddHours(1), null, EventOutcome.Success)
        ], CancellationToken.None);

        // ADR-067: maxDays=1 wins over the scheduled cap (5 here): one day per call, each resuming at the mark.
        var first = await retention.StartOrJoin(new JournalRetentionRequest(MaxDays: 1));
        Assert.Equal(D(Day1), Assert.Single(first.Days).Day);
        Assert.True(first.Backlog);
        Assert.Null(first.ArchivedThroughBefore);
        Assert.Equal(Day2, first.ArchivedThroughAfter);
        Assert.Equal(Day3.AddHours(11).AddMinutes(30), first.Target);
        Assert.Null(first.Reorganize);

        var second = await retention.StartOrJoin(new JournalRetentionRequest(MaxDays: 1, Reorganize: true));
        Assert.Equal(D(Day2), Assert.Single(second.Days).Day);
        Assert.Equal(Day2, second.ArchivedThroughBefore);
        Assert.Equal(Day3, second.ArchivedThroughAfter);
        var reorganized = Assert.IsType<JournalReorganizeResult>(second.Reorganize);
        Assert.Null(reorganized.Error);
        Assert.True(reorganized.JournalMbBefore >= reorganized.JournalMbAfter);
        Assert.Equal(1, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE EventType = 'twin.test.unlisted'"));
    }

    [Fact]
    public async Task ADayBeforeTheMarkNeverHoldsTheBacklogInPlace()
    {
        var clock = new ManualClock(Day3.AddHours(12).AddMinutes(30));
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?>
        {
            ["Twin:Archive:Provider"] = "FileSystem",
            ["Twin:Archive:Path"] = _archiveRoot,
            ["Twin:JournalRetention:MaxJournalMb"] = "0"
        }, s =>
        {
            s.AddSingleton<TimeProvider>(clock).Configure<JournalRetentionOptions>(o => (o.MaxDaysPerRun, o.MaxLateDaysPerRun) = (1, 0));
            // The store also answers with the day before the mark (uat, Nov 25 to Dec 6, 2026: the mark never moved).
            s.AddSingleton<ITwinStore>(sp => EarlierDayStore.Over(ActivatorUtilities.CreateInstance<EfTwinStore>(sp)));
        });
        var store = app.Services.GetRequiredService<ITwinStore>();
        var archive = app.Services.GetRequiredService<IJournalArchive>();
        var retention = app.Services.GetRequiredService<JournalRetentionService>();
        await store.AppendEventsIfNewAsync(
        [
            Lifecycle("d1", "twin.test.unlisted", Day1.AddHours(1), null, EventOutcome.Success),
            Lifecycle("d2", "twin.test.unlisted", Day2.AddHours(1), null, EventOutcome.Success)
        ], CancellationToken.None);
        await archive.WriteMetaAsync(new JournalArchiveMeta(Day1, Day2), CancellationToken.None);

        var report = await retention.RunAsync(olderThanDays: null, CancellationToken.None);

        Assert.Equal(DateOnly.FromDateTime(Day2.UtcDateTime), Assert.Single(report.Days).Day);
        Assert.True(report.ArchivedThroughAfter > Day2);
        Assert.True((await archive.ReadMetaAsync(CancellationToken.None))!.ArchivedThrough > Day2);
    }

    [Fact]
    public async Task AFailedStatisticsRefreshIsReportedAndTheRunStillSucceeds()
    {
        var clock = new ManualClock(Day2.AddHours(12));
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?>
        {
            ["Twin:Archive:Provider"] = "FileSystem",
            ["Twin:Archive:Path"] = _archiveRoot
        }, s =>
        {
            s.AddSingleton<TimeProvider>(clock).Configure<JournalRetentionOptions>(o => o.StatisticsRefreshThreshold = 0);
            // The refresh times out (as it did on S0) after the day is archived and compacted.
            s.AddSingleton<ITwinStore>(sp => StatisticsTimeoutStore.Over(ActivatorUtilities.CreateInstance<EfTwinStore>(sp)));
        });
        var store = app.Services.GetRequiredService<ITwinStore>();
        await store.AppendEventsIfNewAsync([Lifecycle("plain", "twin.test.unlisted", Day1.AddHours(1), null, EventOutcome.Success)], default);
        var retention = app.Services.GetRequiredService<JournalRetentionService>();

        var report = await retention.StartOrJoin(0.5);

        Assert.Null(report.Skipped);
        Assert.Equal("age", Assert.Single(report.Days).Reason);
        Assert.Contains("statistics timed out", report.StatisticsError);
        Assert.Equal(Day2, (await app.Services.GetRequiredService<IJournalArchive>().ReadMetaAsync(default))!.ArchivedThrough);
        Assert.Null(retention.LastError);
        Assert.Equal(0, await app.ScalarAsync("SELECT COUNT(*) FROM ObservedEvents WHERE IdempotencyKey = 'test:plain'"));
    }

    [Fact]
    public async Task StatisticsRefreshTouchesOnlyTheNarrowIndexesAndSkipsMissingOnes()
    {
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync());
        var store = app.Services.GetRequiredService<ITwinStore>();
        await store.AppendEventsIfNewAsync([Lifecycle("a", "twin.test.unlisted", Day1.AddHours(1), null, EventOutcome.Success), Lifecycle("b", "twin.test.unlisted", Day2.AddHours(1), "c", EventOutcome.Failure)], default);
        // A database from before one of the indexes: that statistic is skipped, the others still refresh.
        await app.ScalarAsync($"DROP INDEX [{TwinDbContext.RecentJournalIndexName}] ON dbo.ObservedEvents");
        Task<long> Stamp(string name) => app.ScalarAsync(
            "SELECT ISNULL(SUM(DATEDIFF_BIG(millisecond, '2000-01-01', p.last_updated) + p.rows_sampled), -1) FROM sys.stats s " +
            $"CROSS APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) p WHERE s.object_id = OBJECT_ID('dbo.ObservedEvents') AND s.name = '{name}'");
        var narrow = EfTwinStore.JournalStatistics.Where(n => n != TwinDbContext.RecentJournalIndexName).ToList();
        var before = new Dictionary<string, long>();
        foreach (var name in narrow.Append("PK_ObservedEvents"))
        {
            before[name] = await Stamp(name);
        }

        await store.RefreshJournalStatisticsAsync(default);

        foreach (var name in narrow)
        {
            Assert.True(await Stamp(name) > before[name], $"{name} was not refreshed");
        }
        Assert.Equal(before["PK_ObservedEvents"], await Stamp("PK_ObservedEvents"));
    }

    [Fact]
    public async Task StartupTurnsOnAsynchronousStatisticsUpdates()
    {
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync());
        _ = app.Services.GetRequiredService<ITwinStore>();

        Assert.Equal(1, await app.ScalarAsync("SELECT CAST(is_auto_update_stats_async_on AS int) FROM sys.databases WHERE database_id = DB_ID()"));
        Assert.Equal(1, await app.ScalarAsync("SELECT CAST(value AS int) FROM sys.database_scoped_configurations WHERE name = 'ASYNC_STATS_UPDATE_WAIT_AT_LOW_PRIORITY'"));
    }

    private static async Task<string> AnswerAsync(TwinQueryService queries, TwinTimeTravel timeTravel, DateTimeOffset at)
    {
        var stateAt = await queries.GetStateAtAsync(at, default);
        var dump = await ReadModelDump.DumpAsync((await timeTravel.ResolveAsync(at, default)).Model);
        return JsonSerializer.Serialize(new { stateAt = stateAt with { HistoryStartsAt = null }, dump }, IntakeJson.Options);
    }

    private static ObservedEvent Lifecycle(string key, string type, DateTimeOffset at, string? chainId, EventOutcome outcome) => new()
    {
        EventId = key,
        IdempotencyKey = $"test:{key}",
        Source = EventSourceKind.GitHub,
        SourceEventId = key,
        EventType = type,
        SubjectType = "build",
        SubjectId = key,
        Predicate = "finished",
        OccurredAt = at,
        IngestedAt = at,
        Channel = IngestionChannel.Webhook,
        ChainId = chainId,
        Outcome = outcome,
        Summary = key,
        PayloadJson = "{}"
    };
}

/// <summary>The real store, except that the statistics refresh times out.</summary>
public class StatisticsTimeoutStore : DispatchProxy
{
    // DispatchProxy calls the parameterless constructor inside Create: hand it the inner store on this thread.
    [ThreadStatic]
    private static ITwinStore? _next;

    private readonly ITwinStore _inner = _next ?? throw new InvalidOperationException("Use StatisticsTimeoutStore.Over.");

    public static ITwinStore Over(ITwinStore inner)
    {
        _next = inner;
        try
        {
            return Create<ITwinStore, StatisticsTimeoutStore>();
        }
        finally
        {
            _next = null;
        }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(ITwinStore.RefreshJournalStatisticsAsync))
        {
            return Task.FromException(new TimeoutException("statistics timed out"));
        }
        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }
}

/// <summary>The real store, except that the journal's day list also starts one day before the asked-for start.</summary>
public class EarlierDayStore : DispatchProxy
{
    [ThreadStatic]
    private static ITwinStore? _next;

    private readonly ITwinStore _inner = _next ?? throw new InvalidOperationException("Use EarlierDayStore.Over.");

    public static ITwinStore Over(ITwinStore inner)
    {
        _next = inner;
        try
        {
            return Create<ITwinStore, EarlierDayStore>();
        }
        finally
        {
            _next = null;
        }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(ITwinStore.GetJournalDaysAsync) && args![0] is DateTimeOffset from)
        {
            return WithEarlierDayAsync(from, (Task<IReadOnlyList<DateOnly>>)targetMethod.Invoke(_inner, args)!);
        }
        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static async Task<IReadOnlyList<DateOnly>> WithEarlierDayAsync(DateTimeOffset from, Task<IReadOnlyList<DateOnly>> days)
        => [DateOnly.FromDateTime(from.UtcDateTime).AddDays(-1), .. await days];
}
