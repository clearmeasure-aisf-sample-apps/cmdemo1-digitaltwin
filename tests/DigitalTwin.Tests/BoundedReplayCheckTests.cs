using DigitalTwin.Application.Intake;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Systems;
using DigitalTwin.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>ADR-057: the per-release bounded replay check normalizes the newest raw events twice and compares the facts.</summary>
public sealed class BoundedReplayCheckTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private const string PrimaryPush = """{"ref":"refs/heads/main","after":"def456","repository":{"name":"cmdemo1-workorders","full_name":"clearmeasure-aisf-sample-apps/cmdemo1-workorders"},"head_commit":{"id":"def456","message":"Fix","timestamp":"2026-11-29T11:00:00Z"}}""";
    private const string ContosoPush = """{"ref":"refs/heads/main","after":"abc123","repository":{"name":"contoso-storefront","full_name":"contoso-retail/contoso-storefront"},"head_commit":{"id":"abc123","message":"Fix cart","timestamp":"2026-11-29T11:00:00Z"}}""";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "twin-bounded-" + Guid.NewGuid().ToString("N"));
    private readonly SystemRegistry _registry = SystemFixtures.TwoSystems();
    private EfTwinStore _journal = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var options = new DbContextOptionsBuilder<TwinDbContext>().UseSqlite($"Data Source={Path.Combine(_directory, "twin.db")}").Options;
        var factory = new Factory(options);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
        }
        _journal = new EfTwinStore(factory, "cmdemo1");
    }

    public Task DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a temp directory left behind does not affect the result.
        }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task TheNewestProcessedRawEventsGiveIdenticalFactsThatAreAlreadyInTheJournal()
    {
        var raw = new FakeRawStore([Processed(Webhook(PrimaryPush), 1), Processed(Webhook(ContosoPush), 2), Processed(Batch(), 3)]);
        await JournalPrimaryFactsAsync(raw.Rows);

        var report = await Check(raw).RunAsync(BoundedReplayCheck.DefaultWindow, CancellationToken.None);

        Assert.True(report.Passed);
        Assert.True(report.Identical);
        Assert.True(report.JournalComplete);
        Assert.Equal(3, report.RawEvents);
        Assert.True(report.Facts > 2);
        Assert.Equal(report.PassA, report.PassB);
        Assert.StartsWith($"{report.Facts}:", report.PassA, StringComparison.Ordinal);
        Assert.Equal(0, report.Failures);
    }

    [Fact]
    public async Task FactsMissingFromTheJournalAreReportedWithoutFailingTheDeterminismCheck()
    {
        var raw = new FakeRawStore([Processed(Webhook(PrimaryPush), 1)]);

        var report = await Check(raw).RunAsync(BoundedReplayCheck.DefaultWindow, CancellationToken.None);

        Assert.True(report.Passed);
        Assert.False(report.JournalComplete);
        Assert.True(report.MissingFromJournal > 0);
        Assert.NotEmpty(report.SampleMissing);
    }

    [Fact]
    public async Task UnprocessedAndDeadLetteredRawEventsAreLeftOut()
    {
        var pending = Webhook(PrimaryPush) with { Sequence = 1 };
        var dead = Processed(Webhook(ContosoPush), 2) with { DeadLetteredAt = Now };
        var raw = new FakeRawStore([pending, dead]);

        var report = await Check(raw).RunAsync(BoundedReplayCheck.DefaultWindow, CancellationToken.None);

        Assert.Equal(0, report.RawEvents);
        Assert.Equal(0, report.Facts);
        Assert.True(report.Passed);
    }

    [Fact]
    public async Task ARawEventThatCannotBeNormalizedFailsTheCheck()
    {
        var broken = Processed(RawIntakeEvent.ForObservedBatch([], EventSourceKind.GitHub, IngestionChannel.Poll, Now) with { Body = "not json" }, 1);
        var raw = new FakeRawStore([broken, Processed(Webhook(PrimaryPush), 2)]);

        var report = await Check(raw).RunAsync(BoundedReplayCheck.DefaultWindow, CancellationToken.None);

        Assert.False(report.Passed);
        Assert.Equal(1, report.Failures);
        Assert.Contains(broken.Id.ToString(), Assert.Single(report.SampleFailures), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(50, 50)]
    [InlineData(1_000_000, BoundedReplayCheck.MaxWindow)]
    public async Task TheWindowIsClampedAndOnlyTheNewestRowsAreRead(int window, int expectedTake)
    {
        var raw = new FakeRawStore([Processed(Webhook(PrimaryPush), 1), Processed(Webhook(ContosoPush), 2)]);

        await Check(raw).RunAsync(window, CancellationToken.None);

        Assert.Equal(expectedTake, raw.LastTake);
    }

    [Fact]
    public void TheFingerprintIgnoresOrderButNotContent()
    {
        var a = Fact("k1", "{}");
        var b = Fact("k2", "{}");
        var changed = Fact("k2", """{"x":1}""");

        Assert.Equal(BoundedReplayCheck.Fingerprint([("cmdemo1", a), ("cmdemo1", b)]), BoundedReplayCheck.Fingerprint([("cmdemo1", b), ("cmdemo1", a)]));
        Assert.NotEqual(BoundedReplayCheck.Fingerprint([("cmdemo1", a), ("cmdemo1", b)]), BoundedReplayCheck.Fingerprint([("cmdemo1", a), ("cmdemo1", changed)]));
        Assert.NotEqual(BoundedReplayCheck.Fingerprint([("cmdemo1", a)]), BoundedReplayCheck.Fingerprint([("contoso", a)]));
        Assert.StartsWith("2:", BoundedReplayCheck.Fingerprint([("cmdemo1", a), ("cmdemo1", b)]), StringComparison.Ordinal);
    }

    private BoundedReplayCheck Check(IRawIntakeStore raw) => new(raw, Partitioner(), _registry, _journal);

    private IntakePartitioner Partitioner()
        => new(_registry, new IntakeSystemResolver(_registry, new ConnectorInstanceCatalog(_registry, [])), new SystemRouter(_registry));

    private async Task JournalPrimaryFactsAsync(IEnumerable<RawIntakeEvent> rows)
    {
        var partitioner = Partitioner();
        var primary = rows.SelectMany(partitioner.Normalize).Where(s => s.SystemId == "cmdemo1").SelectMany(s => s.Events).ToList();
        await _journal.AppendEventsIfNewAsync(primary, CancellationToken.None);
    }

    private static RawIntakeEvent Processed(RawIntakeEvent raw, long sequence) => raw with { Sequence = sequence, ProcessedAt = Now };

    private static RawIntakeEvent Webhook(string body)
        => RawIntakeEvent.ForWebhook(EventSourceKind.GitHub, IntakeKind.GitHubWebhook, body,
            [new("X-GitHub-Event", "push"), new("X-GitHub-Delivery", Guid.NewGuid().ToString())], Now);

    private static RawIntakeEvent Batch()
        => RawIntakeEvent.ForObservedBatch([Fact("batch-1", """{"n":1}""")], EventSourceKind.GitHub, IngestionChannel.Poll, Now, "cmdemo1");

    private static ObservedEvent Fact(string key, string payload) => new()
    {
        EventId = "evt-" + key,
        IdempotencyKey = key,
        SourceEventId = key,
        EventType = "github.workflow_run",
        SubjectType = "workflow_run",
        SubjectId = key,
        Predicate = "completed",
        OccurredAt = Now,
        PayloadJson = payload
    };

    private sealed class Factory(DbContextOptions<TwinDbContext> options) : IDbContextFactory<TwinDbContext>
    {
        public TwinDbContext CreateDbContext() => new(options);
    }

    private sealed class FakeRawStore(IReadOnlyList<RawIntakeEvent> rows) : IRawIntakeStore
    {
        public IReadOnlyList<RawIntakeEvent> Rows => rows;
        public int LastTake { get; private set; }

        public Task<IReadOnlyList<RawIntakeEvent>> ReadLatestAsync(int take, CancellationToken ct)
        {
            LastTake = take;
            return Task.FromResult<IReadOnlyList<RawIntakeEvent>>([.. rows.OrderByDescending(r => r.Sequence).Take(take).OrderBy(r => r.Sequence)]);
        }

        public Task<RawIntakeEvent?> GetAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<RawIntakeEvent>> ReadPageAsync(long afterSequence, int take, CancellationToken ct) => throw new NotSupportedException();
        public Task MarkProcessedAsync(Guid id, int appliedCount, DateTimeOffset processedAt, CancellationToken ct) => throw new NotSupportedException();
        public Task RecordFailureAsync(Guid id, string failure, bool deadLettered, DateTimeOffset failedAt, CancellationToken ct) => throw new NotSupportedException();
        public Task<RawIntakeStats> GetStatsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<DateOnly>> GetArchivableDaysAsync(DateTimeOffset before, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<RawIntakeEvent>> ReadProcessedDayPageAsync(DateOnly day, long afterSequence, int take, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct) => throw new NotSupportedException();
        public Task<double> GetSizeMbAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
