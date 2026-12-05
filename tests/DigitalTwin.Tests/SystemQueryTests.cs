using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DigitalTwin.Api.Platform;
using DigitalTwin.Application.Services;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Projections;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.ReleaseAndDelivery;
using DigitalTwin.Core.Systems;
using DigitalTwin.Persistence;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>Per-system and platform answers over a real (SQLite in-memory) journal.</summary>
public sealed class SystemQueryServiceTests : IAsyncLifetime, IAsyncDisposable
{
    private static readonly DateTimeOffset Now = TwinStateFixturesClock.Now;
    private SqliteConnection _connection = null!;
    private EfTwinStore _store = null!;
    private SystemQueryService _queries = null!;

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
        _queries = new SystemQueryService(_store, new SystemRouter(SystemFixtures.TwoSystems()), new ManualClock(Now));

        await _store.AppendEventsIfNewAsync(
        [
            SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-workorders/pull/1", at: Now.AddHours(-1)),
            SystemFixtures.Event(EventSourceKind.Octopus, url: "https://clearmeasure.octopus.app/app#/Spaces-355/tasks/ServerTasks-1", pipeline: "app-ui", stage: "prod", at: Now.AddHours(-2)),
            SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/contoso-retail/contoso-api/pull/7", at: Now.AddHours(-3)),
            SystemFixtures.Event(EventSourceKind.Octopus, url: "https://contoso.octopus.app/app#/Spaces-42/tasks/ServerTasks-5", pipeline: "storefront", stage: "prod", at: Now.AddHours(-4)),
            SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-digitaltwin/actions/runs/9", at: Now.AddHours(-5)),
            SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/someone-else/stray-repo/commit/abc", at: Now.AddHours(-6)),
            SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-system/pull/2", at: Now.AddDays(-3))
        ], default);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    async ValueTask IAsyncDisposable.DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task ASystemsEventsContainOnlyThatSystem()
    {
        var contoso = await _queries.GetSystemEventsAsync("contoso", null, null, 50, default);
        Assert.NotNull(contoso);
        Assert.Equal(2, contoso.Count);
        Assert.All(contoso.Events, e => Assert.Equal("contoso", e.SystemId));

        var cmdemo1 = await _queries.GetSystemEventsAsync("CMDEMO1", null, null, 50, default);
        Assert.Equal(2, cmdemo1!.Count);
        Assert.All(cmdemo1.Events, e => Assert.Equal(FactScope.System, e.Scope));
    }

    [Fact]
    public async Task WhatChangedInProdTodayForOneSystemIsOnlyThatSystem()
    {
        var prod = await _queries.GetSystemEventsAsync("contoso", Now.Date, "prod", 50, default);
        var only = Assert.Single(prod!.Events);
        Assert.Equal("storefront", only.PipelineId);
    }

    [Fact]
    public async Task AnUnknownSystemIsNotFound()
        => Assert.Null(await _queries.GetSystemEventsAsync("nope", null, null, 10, default));

    [Fact]
    public async Task ThePlatformAnswerGroupsEventsBySystemAndKeepsTheTwinsOwnSeparately()
    {
        var platform = await _queries.GetPlatformEventsAsync(null, null, 50, default);
        Assert.Equal(["cmdemo1", "contoso"], platform.Systems.Select(s => s.SystemId));
        Assert.Equal([2, 2], platform.Systems.Select(s => s.Count));
        Assert.Equal("clearmeasure-aisf-sample-apps/cmdemo1-digitaltwin", Assert.Single(platform.Platform).RepositoryId);
        Assert.Equal(1, platform.UnrecognizedCount);
    }

    [Fact]
    public async Task UnrecognizedEventsAreListedWithTheirSourceAndTimeAndNoSystem()
    {
        var unrecognized = await _queries.GetUnrecognizedEventsAsync(null, 10, default);
        var stray = Assert.Single(unrecognized.Events);
        Assert.Null(stray.SystemId);
        Assert.Equal(EventSourceKind.GitHub, stray.Source);
        Assert.Equal(Now.AddHours(-6), stray.OccurredAt);
        Assert.Equal("github.com/someone-else/stray-repo", stray.Locator);
    }

    [Fact]
    public async Task TheLimitIsRespected()
    {
        var one = await _queries.GetSystemEventsAsync("cmdemo1", null, null, 1, default);
        Assert.Single(one!.Events);
        Assert.Equal(Now.AddHours(-1), one.Events[0].OccurredAt);
    }

    [Fact]
    public async Task ThePlatformViewListsEverySystemWithItsScopesAndRecentActivity()
    {
        var view = await _queries.ListSystemsAsync(default);
        Assert.Equal(["cmdemo1", "contoso"], view.Systems.Select(s => s.Id));
        var cmdemo1 = view.Systems[0];
        // #75 slice 3a: the repositories as they are today. The twin's own repository deploys through cmdemo1's lifecycle; retired ones are not listed.
        Assert.Contains("cmdemo1-digitaltwin", cmdemo1.Repositories);
        Assert.Equal(1, cmdemo1.Repositories.Count(r => r == "cmdemo1-digitaltwin"));
        foreach (var retired in new[] { "cmdemo1-aisf", "cmdemo1-fworker", "cmdemo1-app2-ui", "cmdemo1-scorecard" })
        {
            Assert.DoesNotContain(retired, cmdemo1.Repositories);
        }
        Assert.DoesNotContain("twin-observer", cmdemo1.Pipelines);
        Assert.DoesNotContain("factory-agentic", cmdemo1.Pipelines);
        Assert.Equal("Spaces-355", cmdemo1.OctopusSpaceId);
        Assert.Equal("prod", cmdemo1.ProductionStage);
        Assert.Equal(2, cmdemo1.EventsLast24Hours);
        Assert.Equal(0, cmdemo1.ActiveDriftCount);
        Assert.Equal(2, view.Systems[1].EventsLast24Hours);
        Assert.Null(view.Systems[1].ActiveDriftCount);
        Assert.Equal(1, view.PlatformEventsLast24Hours);
        Assert.Equal(1, view.UnrecognizedEventsLast24Hours);
    }

    [Fact]
    public async Task TheDashboardPlatformViewListsEverySystemWithoutItsAddresses()
    {
        var view = await _queries.GetDashboardSystemsAsync(default);

        Assert.Equal(["cmdemo1", "contoso"], view.Systems.Select(s => s.Id));
        Assert.Equal(2, view.Systems[0].EventsLast24Hours);
        Assert.Equal(0, view.Systems[0].ActiveDriftCount);
        Assert.Null(view.Systems[1].ActiveDriftCount);
        Assert.Equal(1, view.PlatformEventsLast24Hours);
        Assert.Equal(1, view.UnrecognizedEventsLast24Hours);
        var exposed = typeof(DashboardSystemDto).GetProperties().Select(p => p.Name).ToList();
        Assert.DoesNotContain(exposed, n => n.Contains("Azure", StringComparison.Ordinal) || n.Contains("Octopus", StringComparison.Ordinal) || n.Contains("Repositor", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheDashboardSystemViewListsOnlyThatSystemsRecentEvents()
    {
        var contoso = await _queries.GetDashboardSystemEventsAsync("CONTOSO", default);

        Assert.NotNull(contoso);
        Assert.Equal("contoso", contoso.SystemId);
        Assert.Equal(2, contoso.Count);
        Assert.Equal(contoso.Count, contoso.Events.Count);
        Assert.Null(await _queries.GetDashboardSystemEventsAsync("nope", default));
    }

    [Fact]
    public async Task EachSystemShowsItsOwnLatestProductionVersion()
    {
        var deliveries = new[]
        {
            Delivery("cmdemo1-ui", "ui", "prod", "2.4.2899", Now.AddHours(-30)),
            Delivery("cmdemo1-ui", "ui", "prod", "2.4.2904", Now.AddHours(-2)),
            Delivery("cmdemo1-ui", "ui", "uat", "2.4.2909", Now.AddHours(-1)),
            Delivery("contoso-web", "web", "prod", "7.1.0", Now.AddHours(-3))
        };
        var kind = DigitalTwin.Core.Projections.StateKinds.Delivery;
        await _store.ApplyStateObservationsAsync(deliveries
            .Select(d => DigitalTwin.Core.Projections.StateObservations.ToEvent(kind, kind.Key(d), d, DigitalTwin.Core.Projections.StateObservations.ContentHash(kind, d), EventSourceKind.Octopus, Now))
            .ToList(), default);

        var view = await _queries.ListSystemsAsync(default);
        Assert.Equal(new Dictionary<string, string> { ["ui"] = "2.4.2904" }, view.Systems[0].ProductionVersions);
        Assert.Equal(new Dictionary<string, string> { ["web"] = "7.1.0" }, view.Systems[1].ProductionVersions);
    }

    private static DeliveryExecutionSnapshot Delivery(string project, string deployable, string stage, string version, DateTimeOffset finished) => new()
    {
        DeploymentId = $"Deployments-{version}",
        TaskId = $"ServerTasks-{version}",
        ProjectSlug = project,
        DeployableName = deployable,
        PipelineId = "app-ui",
        StageName = stage,
        ReleaseVersion = version,
        State = "succeeded",
        QueuedAt = finished.AddMinutes(-5),
        StartedAt = finished.AddMinutes(-4),
        FinishedAt = finished
    };

    private sealed class DbFactory(DbContextOptions<TwinDbContext> options) : IDbContextFactory<TwinDbContext>
    {
        public TwinDbContext CreateDbContext() => new(options);
    }
}

public sealed class SystemsConfigurationTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void WithoutSystemsConfiguredTheSinglePlatformIsTheOnlySystem()
    {
        var registry = SystemsConfiguration.Load(Config([]));
        Assert.Equal("cmdemo1", Assert.Single(registry.Systems).SystemSlug);

        var contoso = SystemsConfiguration.Load(Config(new() { ["Twin:Platform:File"] = PlatformDefinitionTests.ContosoPath() }));
        Assert.Equal("contoso", Assert.Single(contoso.Systems).SystemSlug);
    }

    [Fact]
    public void ASystemsArrayLoadsEverySystemInOrder()
    {
        var registry = SystemsConfiguration.Load(Config(new() { ["Twin:Systems:Json"] = SystemsJson() }));
        Assert.Equal(["cmdemo1", "contoso"], registry.Systems.Select(s => s.SystemSlug));
    }

    [Fact]
    public void ASystemsFileThatDoesNotExistStopsStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => SystemsConfiguration.Load(Config(new() { ["Twin:Systems:File"] = "/nonexistent/systems.json" })));
        Assert.Contains("does not exist", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASystemsValueThatIsNotAnArrayStopsStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => SystemsConfiguration.Load(Config(new() { ["Twin:Systems:Json"] = PlatformDefinition.Cmdemo1().ToJson() })));
        Assert.Contains("JSON array", error.Message, StringComparison.Ordinal);
    }

    internal static string SystemsJson()
        => $"[{PlatformDefinition.Cmdemo1().ToJson()},{File.ReadAllText(PlatformDefinitionTests.ContosoPath())}]";
}

/// <summary>The twin host mirroring two systems against real SQL Server.</summary>
[Collection(SqlServerTests.Name)]
public sealed class MultiSystemApiTests(SqlServerFixture sql)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    [Fact]
    public async Task TheTwinMirrorsTwoSystemsAndKeepsEventsNoSystemClaims()
    {
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?>
        {
            ["Twin:Systems:Json"] = SystemsConfigurationTests.SystemsJson()
        });
        using var client = app.CreateAuthedClient();
        var now = DateTimeOffset.UtcNow;
        var store = app.Services.GetRequiredService<ITwinStore>();
        await store.AppendEventsIfNewAsync(
        [
            SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/contoso-retail/contoso-api/pull/7", at: now.AddMinutes(-10)),
            SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-workorders/pull/1", at: now.AddMinutes(-9)),
            SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/someone-else/stray-repo", at: now.AddMinutes(-8))
        ], default);

        var systems = await client.GetFromJsonAsync<JsonElement>("/api/systems", Json);
        Assert.Equal(["cmdemo1", "contoso"], systems.GetProperty("systems").EnumerateArray().Select(s => s.GetProperty("id").GetString()));

        var contoso = await client.GetFromJsonAsync<JsonElement>("/api/systems/contoso/events", Json);
        var contosoEvents = contoso.GetProperty("events").EnumerateArray().ToList();
        Assert.Single(contosoEvents);
        Assert.Equal("contoso-retail/contoso-api", contosoEvents[0].GetProperty("repositoryId").GetString());

        var cmdemo1 = await client.GetFromJsonAsync<JsonElement>("/api/systems/cmdemo1/events", Json);
        Assert.DoesNotContain(cmdemo1.GetProperty("events").EnumerateArray(), e => e.GetProperty("systemId").GetString() == "contoso");

        var unrecognized = await client.GetFromJsonAsync<JsonElement>("/api/platform/unrecognized", Json);
        Assert.Contains(unrecognized.GetProperty("events").EnumerateArray(), e => e.GetProperty("locator").GetString() == "github.com/someone-else/stray-repo");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/systems/nope/events")).StatusCode);
        using var anonymous = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/systems")).StatusCode);

        // The dashboard's platform and per-system views are public, without addresses.
        var board = await anonymous.GetFromJsonAsync<JsonElement>("/api/dashboard/systems", Json);
        Assert.Equal(["cmdemo1", "contoso"], board.GetProperty("systems").EnumerateArray().Select(s => s.GetProperty("id").GetString()));
        Assert.False(board.GetProperty("systems")[0].TryGetProperty("azureSubscriptionId", out _));
        var boardContoso = await anonymous.GetFromJsonAsync<JsonElement>("/api/dashboard/systems/contoso/events", Json);
        Assert.Single(boardContoso.GetProperty("events").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/api/dashboard/systems/nope/events")).StatusCode);
        Assert.Contains("systems-strip", await anonymous.GetStringAsync("/"), StringComparison.Ordinal);
        // Connector health is public for the dashboard pill (#78), without scopes or error text.
        var connectors = await anonymous.GetFromJsonAsync<JsonElement>("/api/dashboard/connectors", Json);
        Assert.Equal(JsonValueKind.Array, connectors.ValueKind);
        Assert.All(connectors.EnumerateArray(), c =>
        {
            Assert.False(c.TryGetProperty("scope", out _));
            Assert.False(c.TryGetProperty("lastError", out _));
        });
        Assert.Contains("pill-connectors", await anonymous.GetStringAsync("/"), StringComparison.Ordinal);

        var tools = await McpAsync(client, """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
        Assert.Contains("list_systems", tools, StringComparison.Ordinal);
        Assert.Contains("get_system_events", tools, StringComparison.Ordinal);
        Assert.Contains("get_unrecognized_events", tools, StringComparison.Ordinal);
        var listed = await McpAsync(client, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_systems","arguments":{}}}""");
        Assert.Contains("contoso", listed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EachWatchedSystemHasItsOwnPartitionAndEveryAnswerNamesItsSystem()
    {
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?>
        {
            ["Twin:Systems:Json"] = SystemsConfigurationTests.SystemsJson()
        });
        using var client = app.CreateAuthedClient();
        var now = DateTimeOffset.UtcNow;
        var partitions = app.Services.GetRequiredService<ISystemStores>();
        Assert.Equal(["cmdemo1", "contoso"], partitions.SystemIds);
        // The same Octopus id in both systems: separate partitions (dbo and twin_contoso) keep both.
        foreach (var (system, pipeline, project, version) in new[] { ("cmdemo1", "app-ui", "cmdemo1-ui", "2.4.100"), ("contoso", "storefront", "contoso-web", "1.0.1") })
        {
            var delivery = new DeliveryExecutionSnapshot
            {
                DeploymentId = "Deployments-1",
                TaskId = "ServerTasks-1",
                ProjectSlug = project,
                PipelineId = pipeline,
                StageName = "prod",
                ReleaseVersion = version,
                State = "succeeded",
                QueuedAt = now.AddHours(-1),
                StartedAt = now.AddHours(-1),
                FinishedAt = now.AddMinutes(-50),
                TaskUrl = $"https://example.test/{project}"
            };
            var state = StateObservations.ToEvent(StateKinds.Delivery, delivery.DeploymentId, delivery, StateObservations.ContentHash(StateKinds.Delivery, delivery), EventSourceKind.Octopus, now.AddMinutes(-50));
            state.SystemId = system;
            var store = partitions.Partition(system);
            await store.AppendEventsIfNewAsync([state], default);
            await store.ApplyStateObservationsAsync([state], default);
        }

        var health = await client.GetFromJsonAsync<JsonElement>("/health", Json);
        Assert.Equal("all", health.GetProperty("mirrorStage").GetString());
        Assert.Equal(["cmdemo1", "contoso"], health.GetProperty("watchedSystems").EnumerateArray().Select(s => s.GetProperty("id").GetString()));

        var contosoDeployments = await client.GetFromJsonAsync<JsonElement>("/api/deployments?system=contoso", Json);
        Assert.Equal(["storefront"], contosoDeployments.EnumerateArray().Select(d => d.GetProperty("pipelineId").GetString()));
        var cmdemo1Deployments = await client.GetFromJsonAsync<JsonElement>("/api/deployments", Json);
        Assert.Equal(["app-ui"], cmdemo1Deployments.EnumerateArray().Select(d => d.GetProperty("pipelineId").GetString()));

        var summary = await client.GetFromJsonAsync<JsonElement>("/api/twin/summary?system=contoso", Json);
        Assert.Equal("contoso", summary.GetProperty("systemSlug").GetString());
        var chains = await client.GetFromJsonAsync<JsonElement>("/api/change-chains?system=contoso", Json);
        Assert.Equal("contoso", chains.GetProperty("systemId").GetString());
        Assert.All(chains.GetProperty("chains").EnumerateArray(), c => Assert.Equal("contoso", c.GetProperty("systemId").GetString()));
        var board = await client.GetFromJsonAsync<JsonElement>("/api/dashboard/state?system=contoso", Json);
        Assert.Equal("contoso", board.GetProperty("systemId").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/twin/summary?system=nope")).StatusCode);

        var mcp = await McpAsync(client, """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_summary","arguments":{"system":"contoso"}}}""");
        Assert.Contains("storefront", mcp, StringComparison.Ordinal);
        Assert.DoesNotContain("app-ui", mcp, StringComparison.Ordinal);
        var unknown = await McpAsync(client, """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"get_summary","arguments":{"system":"nope"}}}""");
        Assert.Contains("nope", unknown, StringComparison.Ordinal);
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
