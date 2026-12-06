using DigitalTwin.Application.Services;
using DigitalTwin.Core.ChangeChains;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Projections;
using DigitalTwin.Core.ReleaseAndDelivery;
using DigitalTwin.Core.Systems;
using DigitalTwin.Persistence;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>
/// ADR-055: one twin mirrors two configured systems (cmdemo1 and the contoso example) without mixing their data. Each system's
/// facts land in its own partition, and every answer (summary, deployments, change chains, DORA, events) names its system and
/// holds only that system's data, even when both systems' tools use the same ids (Octopus Deployments-1, Releases-1).
/// </summary>
public sealed class MultiSystemPartitionTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = TwinStateFixturesClock.Now;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "twin-partitions-" + Guid.NewGuid().ToString("N"));
    private SystemRegistry _registry = null!;
    private SystemPartitionStores _partitions = null!;
    private EfTwinStore _primary = null!;
    private SystemViews _views = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var connectionString = $"Data Source={Path.Combine(_directory, "twin.db")}";
        var options = new DbContextOptionsBuilder<TwinDbContext>().UseSqlite(connectionString).Options;
        var factory = new Factory(options);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
        }
        _registry = SystemFixtures.TwoSystems();
        _primary = new EfTwinStore(factory, "cmdemo1");
        _partitions = new SystemPartitionStores(_primary, _registry.Systems.Select(s => s.SystemSlug).ToList(), connectionString);
        await _partitions.InitializeAsync(CancellationToken.None);
        var clock = new ManualClock(Now);
        var primaryQueries = new TwinQueryService(_primary, new TwinTimeTravel(_primary, new DisabledJournalArchive(), clock), new RateLimits(), new IdleIntake(), _registry.Primary);
        _views = new SystemViews(_registry, _partitions, primaryQueries, new RateLimits(), new IdleIntake(), clock);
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
    public void EachNonPrimarySystemHasItsOwnSchemaOrDatabase()
    {
        Assert.Equal("twin_contoso", SystemPartitionStores.SchemaFor("contoso"));
        Assert.Equal("twin_acme_east", SystemPartitionStores.SchemaFor("Acme-East"));
        Assert.Contains("twin-twin_contoso.db", SystemPartitionStores.SqliteConnectionFor("Data Source=/data/twin.db", "contoso"), StringComparison.Ordinal);
        Assert.Contains("file:mem-twin_contoso?mode=memory", SystemPartitionStores.SqliteConnectionFor("Data Source=file:mem?mode=memory&cache=shared", "contoso"), StringComparison.Ordinal);
        Assert.Equal(["cmdemo1", "contoso"], _partitions.SystemIds);
        Assert.Same(_primary, _partitions.Partition("cmdemo1"));
        Assert.NotSame(_primary, _partitions.Partition("CONTOSO"));
        Assert.Throws<KeyNotFoundException>(() => _partitions.Partition("nope"));
    }

    [Fact]
    public void ADefaultConnectorWebhookAboutAnotherSystemIsNormalizedWithThatSystemsRulesAndStampedWithIt()
    {
        var partitioner = Partitioner(_registry);
        const string push = """{"ref":"refs/heads/main","after":"abc123","repository":{"name":"contoso-storefront","full_name":"contoso-retail/contoso-storefront"},"head_commit":{"id":"abc123","message":"Fix cart","timestamp":"2026-11-29T11:00:00Z"}}""";

        var facts = partitioner.Normalize(GitHubWebhook("push", push));

        var only = Assert.Single(facts);
        Assert.Equal("contoso", only.SystemId);
        Assert.All(only.Events, e => Assert.Equal("contoso", e.SystemId));
        Assert.Equal("storefront", only.Events[0].PipelineId);
    }

    [Fact]
    public void APrimarySystemWebhookStaysInThePrimaryPartition()
    {
        const string push = """{"ref":"refs/heads/main","after":"def456","repository":{"name":"cmdemo1-workorders","full_name":"clearmeasure-aisf-sample-apps/cmdemo1-workorders"},"head_commit":{"id":"def456","message":"Fix","timestamp":"2026-11-29T11:00:00Z"}}""";

        var only = Assert.Single(Partitioner(_registry).Normalize(GitHubWebhook("push", push)));

        Assert.Equal("cmdemo1", only.SystemId);
        Assert.All(only.Events, e => Assert.Equal("cmdemo1", e.SystemId));
    }

    [Fact]
    public void ARecordThatNamesItsSystemGoesThereWithItsStateObservations()
    {
        var delivery = Delivery("Deployments-1", "contoso-web", "storefront", "web", "prod", "1.0.1");
        var state = StateObservations.ToEvent(StateKinds.Delivery, delivery.DeploymentId, delivery, StateObservations.ContentHash(StateKinds.Delivery, delivery), EventSourceKind.Octopus, Now);
        var raw = RawIntakeEvent.ForObservedBatch([state], EventSourceKind.Octopus, IngestionChannel.Poll, Now, "contoso");

        var only = Assert.Single(Partitioner(_registry).Normalize(raw));

        Assert.Equal("contoso", only.SystemId);
        Assert.True(StateObservations.IsStateEvent(Assert.Single(only.Events)));
    }

    [Fact]
    public void AMixedPollBatchIsSplitByTheSystemEachFactNames()
    {
        var contosoFact = SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/contoso-retail/contoso-api/pull/7", at: Now);
        var cmdemo1Fact = SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-workorders/pull/1", at: Now);
        var strayFact = SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/someone-else/stray-repo/pull/3", at: Now);
        var raw = RawIntakeEvent.ForObservedBatch([contosoFact, cmdemo1Fact, strayFact], EventSourceKind.GitHub, IngestionChannel.Poll, Now);

        var facts = Partitioner(_registry).Normalize(raw).ToDictionary(f => f.SystemId, f => f.Events.Select(e => e.SourceUrl).ToList());

        Assert.Equal(["https://github.com/contoso-retail/contoso-api/pull/7"], facts["contoso"]);
        // Unrecognized facts stay with the receiving (primary) system, where they are listed as unrecognized.
        Assert.Equal(2, facts["cmdemo1"].Count);
    }

    [Fact]
    public void WithOneWatchedSystemNothingIsRouted()
    {
        var single = new SystemRegistry([PlatformDefinition.Cmdemo1()]);
        var contosoFact = SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/contoso-retail/contoso-api/pull/7", at: Now);

        var only = Assert.Single(Partitioner(single).Normalize(RawIntakeEvent.ForObservedBatch([contosoFact], EventSourceKind.GitHub, IngestionChannel.Poll, Now)));

        Assert.Equal("cmdemo1", only.SystemId);
    }

    [Fact]
    public async Task TwoSystemsWithTheSameOctopusIdsKeepTheirDeploymentsReleasesAndChainsApart()
    {
        // Both Octopus instances number their deployments and releases from 1: one shared table would let the last write win.
        await ProjectAsync("cmdemo1",
            Release("Releases-1", "cmdemo1-ui", "app-ui", "ui", "2.4.100"),
            Delivery("Deployments-1", "cmdemo1-ui", "app-ui", "ui", "tdd", "2.4.100", hoursAgo: 5),
            Delivery("Deployments-2", "cmdemo1-ui", "app-ui", "ui", "uat", "2.4.100", hoursAgo: 4),
            Delivery("Deployments-3", "cmdemo1-ui", "app-ui", "ui", "prod", "2.4.100", hoursAgo: 3));
        await ProjectAsync("contoso",
            Release("Releases-1", "contoso-web", "storefront", "web", "1.0.1"),
            Delivery("Deployments-1", "contoso-web", "storefront", "web", "dev", "1.0.1", hoursAgo: 2),
            Delivery("Deployments-2", "contoso-web", "storefront", "web", "prod", "1.0.1", hoursAgo: 1));

        var cmdemo1 = _views.Queries(null)!;
        var contoso = _views.Queries("contoso")!;
        Assert.Same(cmdemo1, _views.Queries("cmdemo1"));
        Assert.Null(_views.Queries("nope"));

        var cmdemo1Deployments = await cmdemo1.GetDeploymentsAsync(null, null, 100, null, CancellationToken.None);
        var contosoDeployments = await contoso.GetDeploymentsAsync(null, null, 100, null, CancellationToken.None);
        Assert.Equal(3, cmdemo1Deployments.Count);
        Assert.All(cmdemo1Deployments, d => Assert.Equal("app-ui", d.PipelineId));
        Assert.Equal(2, contosoDeployments.Count);
        Assert.All(contosoDeployments, d => Assert.Equal("storefront", d.PipelineId));
        Assert.Equal("1.0.1", contosoDeployments.Single(d => d.DeploymentId == "Deployments-1").ReleaseVersion);
        Assert.Equal("2.4.100", cmdemo1Deployments.Single(d => d.DeploymentId == "Deployments-1").ReleaseVersion);

        var cmdemo1Chains = await cmdemo1.GetChangeChainsAsync(null, 20, null, CancellationToken.None);
        var contosoChains = await contoso.GetChangeChainsAsync(null, 20, null, CancellationToken.None);
        Assert.Equal("cmdemo1", cmdemo1Chains.SystemId);
        Assert.Equal("contoso", contosoChains.SystemId);
        var uiChain = Assert.Single(cmdemo1Chains.Chains);
        Assert.Equal(("app-ui", "2.4.100", "cmdemo1"), (uiChain.PipelineId, uiChain.Version, uiChain.SystemId));
        var webChain = Assert.Single(contosoChains.Chains);
        Assert.Equal(("storefront", "1.0.1", "contoso"), (webChain.PipelineId, webChain.Version, webChain.SystemId));
        // Every environment of each system is mirrored, so each chain reaches its own production stage.
        Assert.Equal(ChainOutcome.Delivered, uiChain.Outcome);
        Assert.Equal(ChainOutcome.Delivered, webChain.Outcome);
        Assert.Equal(["tdd", "uat", "prod"], uiChain.Stages.Where(s => s is { Status: ChainStageStatus.Succeeded, Kind: >= ChainStageKind.Tdd }).Select(s => s.Kind.ToString().ToLowerInvariant()));

        var contosoSummary = await contoso.GetSummaryAsync(null, CancellationToken.None);
        Assert.Equal("contoso", contosoSummary.SystemSlug);
        Assert.Equal(["dev", "prod"], contosoSummary.Stages.Select(s => s.Stage.Name).Where(n => n is "dev" or "prod"));
        Assert.DoesNotContain(contosoSummary.Pipelines, p => p.Definition.Id == "app-ui");
        Assert.Equal("1.0.1", contosoSummary.Pipelines.Single(p => p.Definition.Id == "storefront").StageVersions["prod"]);
        var cmdemo1Summary = await cmdemo1.GetSummaryAsync(null, CancellationToken.None);
        Assert.Equal("cmdemo1", cmdemo1Summary.SystemSlug);
        Assert.Equal("2.4.100", cmdemo1Summary.Pipelines.Single(p => p.Definition.Id == "app-ui").StageVersions["prod"]);

        Assert.Equal("contoso", (await contoso.GetChainDoraAsync(28, null, null, CancellationToken.None)).SystemId);
        Assert.Equal("contoso", (await contoso.GetDashboardStateAsync(null, CancellationToken.None)).SystemId);
    }

    [Fact]
    public async Task JournalEventsCarryTheirSystemAndThePlatformViewsReadEveryPartition()
    {
        var contosoFact = SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/contoso-retail/contoso-api/pull/7", at: Now.AddMinutes(-5));
        var cmdemo1Fact = SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-workorders/pull/1", at: Now.AddMinutes(-4));
        foreach (var facts in Partitioner(_registry).Normalize(RawIntakeEvent.ForObservedBatch([contosoFact, cmdemo1Fact], EventSourceKind.GitHub, IngestionChannel.Poll, Now)))
        {
            await _partitions.Partition(facts.SystemId).AppendEventsIfNewAsync(facts.Events, CancellationToken.None);
        }
        // A row written before ADR-055 has no system: it belongs to the partition it sits in.
        var legacy = SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-system/pull/2", at: Now.AddMinutes(-3));
        await new EfTwinStore(new Factory(new DbContextOptionsBuilder<TwinDbContext>().UseSqlite($"Data Source={Path.Combine(_directory, "twin.db")}").Options)).AppendEventIfNewAsync(legacy, CancellationToken.None);

        // The replay check forces one semantic rebuild while such rows are left (ADR-055).
        Assert.Equal(1, await _primary.CountJournalRowsWithoutSystemAsync(CancellationToken.None));
        Assert.Equal(0, await _partitions.Partition("contoso").CountJournalRowsWithoutSystemAsync(CancellationToken.None));

        var contosoEvents = await _views.Queries("contoso")!.QueryEventsAsync(null, null, null, null, null, null, 50, CancellationToken.None);
        var cmdemo1Events = await _views.Queries(null)!.QueryEventsAsync(null, null, null, null, null, null, 50, CancellationToken.None);
        Assert.Equal(["https://github.com/contoso-retail/contoso-api/pull/7"], contosoEvents.Select(e => e.SourceUrl));
        Assert.All(contosoEvents, e => Assert.Equal("contoso", e.SystemId));
        Assert.Equal(2, cmdemo1Events.Count);
        Assert.All(cmdemo1Events, e => Assert.Equal("cmdemo1", e.SystemId));

        var platform = new SystemQueryService(_primary, new SystemRouter(_registry), new ManualClock(Now), _partitions);
        var contosoRouted = await platform.GetSystemEventsAsync("contoso", Now.AddHours(-1), null, 50, CancellationToken.None);
        Assert.Equal("contoso-retail/contoso-api", Assert.Single(contosoRouted!.Events).RepositoryId);
        var listed = await platform.ListSystemsAsync(CancellationToken.None);
        Assert.Equal(1, listed.Systems.Single(s => s.Id == "contoso").EventsLast24Hours);
        Assert.Equal(2, listed.Systems.Single(s => s.Id == "cmdemo1").EventsLast24Hours);
        // Each system's drift comes from its own partition now, so contoso reports a count instead of "not observed".
        Assert.Equal(0, listed.Systems.Single(s => s.Id == "contoso").ActiveDriftCount);

        // ADR-060: a retired system stays listed with its history, marked retired.
        var lifecycle = new SystemLifecycle(_registry);
        lifecycle.Apply(["contoso"]);
        var afterRetire = new SystemQueryService(_primary, new SystemRouter(_registry), new ManualClock(Now), _partitions, lifecycle);
        var retiredList = await afterRetire.ListSystemsAsync(CancellationToken.None);
        Assert.True(retiredList.Systems.Single(s => s.Id == "contoso").Retired);
        Assert.Equal(1, retiredList.Systems.Single(s => s.Id == "contoso").EventsLast24Hours);
        Assert.False(retiredList.Systems.Single(s => s.Id == "cmdemo1").Retired);
        Assert.Single((await afterRetire.GetSystemEventsAsync("contoso", Now.AddHours(-1), null, 50, CancellationToken.None))!.Events);
        var retiredDashboard = await afterRetire.GetDashboardSystemsAsync(CancellationToken.None);
        Assert.True(retiredDashboard.Systems.Single(s => s.Id == "contoso").Retired);
        Assert.False(retiredDashboard.Systems.Single(s => s.Id == "cmdemo1").Retired);
    }

    private async Task ProjectAsync(string systemId, params object[] items)
    {
        var events = items.Select((item, i) =>
        {
            var kind = item is ReleaseSnapshot ? StateKinds.Release : StateKinds.Delivery;
            var key = kind.Key(item);
            var e = StateObservations.ToEvent(kind, key, item, StateObservations.ContentHash(kind, item), EventSourceKind.Octopus, Now.AddSeconds(-items.Length + i));
            e.SystemId = systemId;
            return e;
        }).ToList();
        var store = _partitions.Partition(systemId);
        await store.AppendEventsIfNewAsync(events, CancellationToken.None);
        await store.ApplyStateObservationsAsync(events, CancellationToken.None);
    }

    private static ReleaseSnapshot Release(string id, string project, string pipeline, string deployable, string version) => new()
    {
        ReleaseId = id,
        ProjectSlug = project,
        PipelineId = pipeline,
        DeployableName = deployable,
        Version = version,
        CreatedAt = Now.AddHours(-6),
        ReleaseUrl = $"https://example.test/{project}/{id}"
    };

    private static DeliveryExecutionSnapshot Delivery(string id, string project, string pipeline, string deployable, string stage, string version, int hoursAgo = 1) => new()
    {
        DeploymentId = id,
        TaskId = "ServerTasks-" + id,
        ProjectSlug = project,
        PipelineId = pipeline,
        DeployableName = deployable,
        StageName = stage,
        ReleaseVersion = version,
        State = "succeeded",
        QueuedAt = Now.AddHours(-hoursAgo),
        StartedAt = Now.AddHours(-hoursAgo),
        FinishedAt = Now.AddHours(-hoursAgo).AddMinutes(5),
        TaskUrl = $"https://example.test/{project}/{id}"
    };

    private static IntakePartitioner Partitioner(SystemRegistry registry)
        => new(registry, new IntakeSystemResolver(registry, new ConnectorInstanceCatalog(registry, [])), new SystemRouter(registry));

    private static RawIntakeEvent GitHubWebhook(string eventName, string body)
        => RawIntakeEvent.ForWebhook(EventSourceKind.GitHub, IntakeKind.GitHubWebhook, body,
            [new("X-GitHub-Event", eventName), new("X-GitHub-Delivery", Guid.NewGuid().ToString())], Now);

    private sealed class Factory(DbContextOptions<TwinDbContext> options) : IDbContextFactory<TwinDbContext>
    {
        public TwinDbContext CreateDbContext() => new(options);
    }

    private sealed class IdleIntake : IIntakeQueueMonitor
    {
        public Task<IntakeQueueStatus> GetStatusAsync(CancellationToken ct)
            => Task.FromResult(new IntakeQueueStatus("LocalDurable", true, 0, null, null, 0, 0, 0, null, null, 0, 0, null));
    }

    private sealed class RateLimits : IGitHubRateLimitProvider
    {
        public GitHubRateLimitStatus GetStatus() => new(5000, 4800, 200, Now.AddHours(1), 5000, 4900, Now.AddHours(1), "normal", 0, 0, 0, 0, 0, 1500);
        public bool IsRestPaused(out string reason) { reason = string.Empty; return false; }
        public bool IsRestBackoff() => false;
    }
}
