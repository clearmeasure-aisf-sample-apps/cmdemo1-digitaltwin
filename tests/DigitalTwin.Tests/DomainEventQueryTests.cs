using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using System.Text;
using DigitalTwin.Application.Pipelines;
using DigitalTwin.Application.Services;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Normalization;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.ReleaseAndDelivery;
using DigitalTwin.Core.Systems;
using DigitalTwin.Core.Translation;
using DigitalTwin.Persistence;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>Domain events derived on read over a real (SQLite in-memory) journal.</summary>
public sealed class DomainEventQueryServiceTests : IAsyncLifetime, IAsyncDisposable
{
    private static readonly DateTimeOffset Now = TwinStateFixturesClock.Now;
    private SqliteConnection _connection = null!;
    private EfTwinStore _store = null!;
    private DomainEventQueryService _domain = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TwinDbContext>().UseSqlite(_connection).Options;
        var factory = new DbFactory(options);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
        }
        _store = new EfTwinStore(factory);
        _domain = new DomainEventQueryService(_store, new SystemRouter(new SystemRegistry([PlatformDefinition.Cmdemo1()])), new ManualClock(Now));

        await _store.AppendEventsIfNewAsync(DomainEventSeed.Facts(Now), default);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    async ValueTask IAsyncDisposable.DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task DomainEventsAreFilteredByStageTypeAndDeployable()
    {
        var prod = await _domain.QueryAsync(null, "cmdemo1", null, "prod", null, 100, default);
        Assert.Equal([DomainEventTypes.RolledOut, DomainEventTypes.ReleasePromoted, DomainEventTypes.DeploymentSucceeded], prod.Events.Select(e => e.Type).Order(StringComparer.Ordinal).Reverse());
        Assert.False(prod.ScanLimitReached);

        var failed = await _domain.QueryAsync(null, null, "Work Orders UI", null, DomainEventTypes.BuildFailed, 100, default);
        var build = Assert.Single(failed.Events);
        Assert.Equal(["Unit tests"], build.DecidingSteps);

        var byPipeline = await _domain.QueryAsync(null, null, "app-ui", null, DomainEventTypes.BuildFailed, 100, default);
        Assert.Single(byPipeline.Events);

        Assert.Empty((await _domain.QueryAsync(null, "contoso", null, null, null, 100, default)).Events);
    }

    [Fact]
    public async Task TerminalDeploymentsCarryStepCoverageFromTheDiscoveredShape()
    {
        using var shapes = new PipelineShapeService(
            [PipelineShapeServiceTests.GitHub(), PipelineShapeServiceTests.Octopus(() => PipelineFixtures.Octopus())],
            new SystemRegistry([PlatformDefinition.Cmdemo1()]), new PipelineBaselineCatalog([]), TimeProvider.System, NullLogger<PipelineShapeService>.Instance);
        await shapes.DiscoverAsync(null, CancellationToken.None);
        var domain = new DomainEventQueryService(_store, new SystemRouter(new SystemRegistry([PlatformDefinition.Cmdemo1()])), new ManualClock(Now), shapes);
        var steps = OctopusTaskDetailsParser.Parse(TaskDetailsFixtures.Read("details-ui-prod-success.json"),
            TaskDetailsFixtures.UiProd with { DeploymentId = "Deployments-900" }, IngestionChannel.Poll, Now.AddMinutes(-20));
        await _store.AppendEventsIfNewAsync([.. steps,
            TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to Prod succeeded for cmdemo1-ui release 2.4.2909 to Prod", "Deployments-900", "Prod", Now.AddMinutes(-10))], CancellationToken.None);

        var result = await domain.QueryAsync(Now.AddHours(-1), "cmdemo1", null, "prod", DomainEventTypes.DeploymentSucceeded, 10, CancellationToken.None);

        var deployment = Assert.Single(result.Events, e => e.DeploymentId == "Deployments-900");
        Assert.Equal("1.5.0", result.TranslatorVersion);
        Assert.True(deployment.StepCoverage!.IsComplete);
        Assert.Equal(shapes.Get("cmdemo1")!.Current!.Fingerprint, deployment.StepCoverage.ShapeFingerprint);
        Assert.NotNull(deployment.StepTotals);
    }

    [Fact]
    public async Task TheUatSuccessBeforeTheWindowStillMakesTheProdDeploymentAPromotion()
    {
        var lastHour = await _domain.QueryAsync(Now.AddHours(-1), null, null, null, DomainEventTypes.ReleasePromoted, 100, default);
        var promoted = Assert.Single(lastHour.Events);
        Assert.Equal("Work Orders UI 1.0.166 promoted to Prod", promoted.Title);
    }

    [Fact]
    public async Task ExplainReturnsTheEvidenceFactsWithoutPayloads()
    {
        var promoted = Assert.Single((await _domain.QueryAsync(null, null, null, null, DomainEventTypes.ReleasePromoted, 10, default)).Events);
        var explained = await _domain.ExplainAsync(promoted.Id, null, default);
        Assert.NotNull(explained);
        Assert.Equal(2, explained.Evidence.Count);
        Assert.All(explained.Evidence, e => Assert.True(e.Id > 0));
        Assert.Equal(EventSourceKind.Octopus, explained.Evidence[0].Source);
        Assert.Null(await _domain.ExplainAsync("de-nope", null, default));
    }

    [Fact]
    public async Task UnrecognizedChangesAreListedAndUnclaimedFactsCounted()
    {
        var unrecognized = await _domain.GetUnrecognizedAsync(null, null, 100, default);
        var change = Assert.Single(unrecognized.Changes);
        Assert.Contains("stcmdemo1tdd", change.Title, StringComparison.Ordinal);
        Assert.Equal(1, unrecognized.UnclaimedFactCount);
    }

    [Fact]
    public async Task AProdRolloutWhoseReleaseNamesItsCommitIsADelivery()
    {
        Assert.Empty((await _domain.QueryAsync(null, null, null, null, DomainEventTypes.ChangeDelivered, 10, CancellationToken.None)).Events);

        await _store.UpsertReleasesAsync(
        [
            new ReleaseSnapshot { ReleaseId = "Releases-166", ProjectSlug = "cmdemo1-ui", PipelineId = "app-ui", DeployableName = "ui", Version = "1.0.166", GitCommitSha = "7222d407c4ab", CreatedAt = Now.AddHours(-3) },
            new ReleaseSnapshot { ReleaseId = "Releases-167", ProjectSlug = "cmdemo1-ui", PipelineId = "app-ui", DeployableName = "ui", Version = "1.0.167", GitCommitSha = null, CreatedAt = Now.AddHours(-1) }
        ], CancellationToken.None);
        var domain = new DomainEventQueryService(_store, new SystemRouter(new SystemRegistry([PlatformDefinition.Cmdemo1()])), new ManualClock(Now));

        var delivered = Assert.Single((await domain.QueryAsync(null, "cmdemo1", null, null, DomainEventTypes.ChangeDelivered, 10, CancellationToken.None)).Events);
        Assert.Equal(("1.0.166", "7222d407c4ab", "prod"), (delivered.Version, delivered.Commit, delivered.Stage));
        Assert.Equal("Work Orders UI 1.0.166 (7222d40) delivered to Prod", delivered.Title);
    }

    [Fact]
    public void ProvenanceSkipsReleasesWithoutACommitOrWithAPipelineSeveralSystemsDeclare()
    {
        var registry = SystemFixtures.TwoSystems();
        var provenance = DomainEventQueryService.Provenance(
        [
            new ReleaseSnapshot { PipelineId = "app-ui", Version = "1.0.1", GitCommitSha = "abc" },
            new ReleaseSnapshot { PipelineId = "app-ui", Version = "1.0.2", GitCommitSha = "" },
            new ReleaseSnapshot { PipelineId = "twin-observer", Version = "1.0.3", GitCommitSha = "def" },
            new ReleaseSnapshot { PipelineId = "storefront", Version = "2.0.0", GitCommitSha = "fed" }
        ], registry);
        Assert.Equal([new ReleaseProvenance("cmdemo1", "app-ui", "1.0.1", "abc"), new ReleaseProvenance("contoso", "storefront", "2.0.0", "fed")], provenance);
    }

    [Fact]
    public void TheRulesListTheCatalogAndVersion()
    {
        var rules = DomainEventQueryService.GetRules();
        Assert.Equal(TranslationRules.Version, rules.TranslatorVersion);
        Assert.Contains(DomainEventTypes.UnrecognizedInfrastructureChange, rules.EventTypes);
        Assert.Contains(rules.Rules, r => r.Action == RuleAction.Ignore);
    }

    private sealed class DbFactory(DbContextOptions<TwinDbContext> options) : IDbContextFactory<TwinDbContext>
    {
        public TwinDbContext CreateDbContext() => new(options);
    }
}

internal static class DomainEventSeed
{
    /// <summary>A failed build, a UAT success two hours ago, its Prod promotion, an unexplained Azure write and a stray repository's PR.</summary>
    public static IReadOnlyList<ObservedEvent> Facts(DateTimeOffset now) => Fresh(
    [
        TranslationFixtures.Job(8001, 901, "Unit tests", "failure", now.AddHours(-3)),
        TranslationFixtures.Run(901, "failure", now.AddHours(-3).AddMinutes(1)),
        TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to UAT succeeded for cmdemo1-ui release 1.0.166 to UAT", "Deployments-500", "UAT", now.AddHours(-2)),
        TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to Prod succeeded for cmdemo1-ui release 1.0.166 to Prod", "Deployments-501", "Prod", now.AddMinutes(-30)),
        TranslationFixtures.AzureWrite("stcmdemo1tdd", "rg-cmdemo1-nonprod", "someone@contoso.com", now.AddMinutes(-20)),
        TranslationFixtures.Fact(EventSourceKind.GitHub, "dev.cdevents.change.created", "stray#1", now.AddMinutes(-10), url: "https://github.com/someone-else/stray-repo/pull/1")
    ]);

    /// <summary>The journal assigns ids.</summary>
    private static List<ObservedEvent> Fresh(IEnumerable<ObservedEvent> facts)
        => facts.Select(f =>
        {
            f.Id = 0;
            return f;
        }).ToList();
}

/// <summary>The twin host answering domain-event questions against real SQL Server.</summary>
[Collection(SqlServerTests.Name)]
public sealed class DomainEventApiTests(SqlServerFixture sql)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    [Fact]
    public async Task DomainEventsRulesAndUnrecognizedChangesAreServedOverRestAndMcp()
    {
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync());
        using var client = app.CreateAuthedClient();
        var store = app.Services.GetRequiredService<ITwinStore>();
        await store.AppendEventsIfNewAsync(DomainEventSeed.Facts(DateTimeOffset.UtcNow), default);

        var events = await client.GetFromJsonAsync<JsonElement>("/api/domain-events?stage=prod", Json);
        var promoted = Assert.Single(events.GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == DomainEventTypes.ReleasePromoted);
        var id = promoted.GetProperty("id").GetString();

        var explained = await client.GetFromJsonAsync<JsonElement>($"/api/domain-events/{id}", Json);
        Assert.Equal(2, explained.GetProperty("evidence").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/domain-events/de-missing")).StatusCode);

        var unrecognized = await client.GetFromJsonAsync<JsonElement>("/api/translation/unrecognized", Json);
        Assert.Equal(1, unrecognized.GetProperty("count").GetInt32());

        var rules = await client.GetFromJsonAsync<JsonElement>("/api/translation/rules", Json);
        Assert.Equal(TranslationRules.Version, rules.GetProperty("translatorVersion").GetString());

        using var anonymous = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/domain-events")).StatusCode);

        var tools = await McpAsync(client, """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        Assert.Contains("query_domain_events", tools, StringComparison.Ordinal);
        Assert.Contains("explain_domain_event", tools, StringComparison.Ordinal);
        Assert.Contains("get_unrecognized_changes", tools, StringComparison.Ordinal);
        var answer = await McpAsync(client, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"query_domain_events","arguments":{"stage":"prod"}}}""");
        Assert.Contains("promoted to Prod", answer, StringComparison.Ordinal);
    }

    private static async Task<string> McpAsync(HttpClient client, string payload)
    {
        using var init = McpRequest("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(init)).StatusCode);
        using var request = McpRequest(payload);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static HttpRequestMessage McpRequest(string payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        return request;
    }
}
