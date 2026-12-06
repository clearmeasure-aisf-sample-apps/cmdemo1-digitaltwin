using DigitalTwin.Core.Systems;
using DigitalTwin.Core.Hierarchy;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DigitalTwin.Application.Connectors;
using DigitalTwin.Application.Services;
using DigitalTwin.Application.Workers;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.ReliabilityAndDrift;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DigitalTwin.Tests;

public sealed class ConnectorHostTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-29T18:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task OneBrokenConnectorDoesNotStopTheOthers()
    {
        var broken = new FakeConnector("github:b", ConnectorKind.GitHub, fail: "401 Bad credentials (token expired)");
        var good = new FakeConnector("octopus:a", ConnectorKind.Octopus);
        var host = Host(T0, broken, good);

        for (var i = 0; i < 3; i++)
        {
            Assert.False(await host.RunOnceAsync(broken, "poll", default));
            Assert.True(await host.RunOnceAsync(good, "poll", default));
        }

        var health = host.GetHealth().ToDictionary(h => h.InstanceId);
        Assert.Equal(ConnectorStatus.Unhealthy, health["github:b"].Status);
        Assert.Equal(3, health["github:b"].ConsecutiveFailures);
        Assert.Equal("poll: 401 Bad credentials (token expired)", health["github:b"].LastError);
        Assert.Equal(ConnectorStatus.Healthy, health["octopus:a"].Status);
        Assert.Equal(3, good.Polls);
    }

    [Fact]
    public async Task TheDashboardViewKeepsStatusButDropsScopeAndErrorText()
    {
        var broken = new FakeConnector("github:b", ConnectorKind.GitHub, fail: "401 Bad credentials for https://api.github.com/repos/secret-org");
        var host = Host(T0, broken);
        Assert.False(await host.RunOnceAsync(broken, "poll", default));

        var health = Assert.Single(host.GetHealth());
        var view = DashboardConnector.From(health);

        Assert.Equal("github:b", view.InstanceId);
        Assert.Equal(ConnectorKind.GitHub, view.Kind);
        Assert.Equal(ConnectorStatus.Unhealthy, view.Status);
        Assert.Equal(1, view.ConsecutiveFailures);
        Assert.Equal((health.SystemId, health.LagSeconds, health.WebhookRejections),
            (view.SystemId, view.LagSeconds, view.WebhookRejections));
        var json = JsonSerializer.Serialize(view);
        Assert.DoesNotContain("secret-org", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Scope", json, StringComparison.Ordinal);
        Assert.DoesNotContain("LastError", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRunningHostKeepsPollingHealthyConnectorsWhileOneThrows()
    {
        var broken = new FakeConnector("github:b", ConnectorKind.GitHub, fail: "boom", interval: TimeSpan.FromMilliseconds(15));
        var good = new FakeConnector("octopus:a", ConnectorKind.Octopus, interval: TimeSpan.FromMilliseconds(15));
        var host = new ConnectorHost([broken, good], TimeProvider.System, NullLogger<ConnectorHost>.Instance);

        using var cts = new CancellationTokenSource();
        var running = host.RunAsync(cts.Token);
        await TwinAppFactory.WaitUntilAsync(() => Task.FromResult(good.Polls >= 3 && broken.Polls >= 3), TimeSpan.FromSeconds(10), "both loops keep ticking");
        await cts.CancelAsync();
        await running;

        var health = host.GetHealth().ToDictionary(h => h.InstanceId);
        Assert.Equal(ConnectorStatus.Healthy, health["octopus:a"].Status);
        Assert.Equal(ConnectorStatus.Unhealthy, health["github:b"].Status);
    }

    [Fact]
    public async Task ARetiredSystemsConnectorsStopPollingAndShowAsRetired()
    {
        var lifecycle = new SystemLifecycle(SystemFixtures.TwoSystems());
        var contoso = new FakeConnector("octopus:contoso", ConnectorKind.Octopus, systemId: "contoso");
        var cmdemo1 = new FakeConnector("octopus:cmdemo1", ConnectorKind.Octopus, systemId: "cmdemo1");
        var host = new ConnectorHost([contoso, cmdemo1], new ManualClock(T0), NullLogger<ConnectorHost>.Instance, lifecycle);
        lifecycle.Apply(["contoso"]);

        Assert.True(await host.RunOnceAsync(contoso, "poll", CancellationToken.None));
        await host.RunOnceAsync(cmdemo1, "poll", CancellationToken.None);
        var backfilled = await host.BackfillAllAsync(null, CancellationToken.None);

        Assert.Equal(0, contoso.Polls);
        Assert.Equal(0, contoso.Backfills);
        Assert.Equal(1, cmdemo1.Polls);
        Assert.Equal("octopus:cmdemo1", Assert.Single(backfilled).Connector.InstanceId);
        var health = host.GetHealth().ToDictionary(h => h.InstanceId);
        Assert.Equal(ConnectorStatus.Retired, health["octopus:contoso"].Status);
        Assert.Equal(ConnectorStatus.Healthy, health["octopus:cmdemo1"].Status);

        lifecycle.Apply([]);
        await host.RunOnceAsync(contoso, "poll", CancellationToken.None);
        Assert.Equal(1, contoso.Polls);
    }

    [Fact]
    public async Task HealthIsPendingUntilTheFirstRunThenShowsLastSuccessAndLag()
    {
        var clock = new ManualClock(T0);
        var connector = new FakeConnector("azure:a", ConnectorKind.Azure, systemId: "cmdemo1", scope: "sub/rg");
        var host = new ConnectorHost([connector], clock, NullLogger<ConnectorHost>.Instance);

        var pending = Assert.Single(host.GetHealth());
        Assert.Equal(ConnectorStatus.Pending, pending.Status);
        Assert.Null(pending.LastSuccessAt);
        Assert.Equal(("cmdemo1", "sub/rg", ConnectorKind.Azure), (pending.SystemId, pending.Scope, pending.Kind));

        await host.RunOnceAsync(connector, "poll", default);
        clock.Now = T0.AddSeconds(42);
        var healthy = Assert.Single(host.GetHealth());
        Assert.Equal(ConnectorStatus.Healthy, healthy.Status);
        Assert.Equal(T0, healthy.LastSuccessAt);
        Assert.Equal(42, healthy.LagSeconds);
        Assert.Equal(1, healthy.Runs);
    }

    [Fact]
    public async Task ASuccessAfterFailuresResetsTheConsecutiveFailures()
    {
        var connector = new FakeConnector("probes:a", ConnectorKind.Probe, fail: "timeout");
        var host = Host(T0, connector);
        await host.RunOnceAsync(connector, "poll", default);
        await host.RunOnceAsync(connector, "poll", default);
        connector.Fail = null;
        await host.RunOnceAsync(connector, "poll", default);

        var health = Assert.Single(host.GetHealth());
        Assert.Equal(ConnectorStatus.Healthy, health.Status);
        Assert.Equal(0, health.ConsecutiveFailures);
        Assert.Null(health.LastError);
        Assert.Equal(3, health.Runs);
    }

    [Fact]
    public async Task AShapeSignalIsRecordedWithItsReason()
    {
        var connector = new FakeConnector("octopus:a", ConnectorKind.Octopus) { Result = new ConnectorPollResult(true, "deployment process edited") };
        var host = Host(T0, connector);
        await host.RunOnceAsync(connector, "poll", default);
        var health = Assert.Single(host.GetHealth());
        Assert.Equal(T0, health.LastShapeSignalAt);
        Assert.Equal("deployment process edited", health.LastShapeSignal);
    }

    [Fact]
    public async Task BackfillRunsEveryConnectorAndIsolatesAFailingOne()
    {
        var a = new FakeConnector("github:a", ConnectorKind.GitHub);
        var b = new FakeConnector("octopus:a", ConnectorKind.Octopus, fail: "space not found");
        var c = new FakeConnector("azure:a", ConnectorKind.Azure);
        var results = await Host(T0, a, b, c).BackfillAllAsync(null, default);

        Assert.Equal([("github:a", true), ("octopus:a", false), ("azure:a", true)], results.Select(r => (r.Connector.InstanceId, r.Succeeded)));
        Assert.Equal("space not found", results[1].Error);
        Assert.Equal(1, a.Backfills);
        Assert.Equal(1, c.Backfills);
    }

    [Fact]
    public void DuplicateInstanceIdsStopStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Host(T0, new FakeConnector("github:a", ConnectorKind.GitHub), new FakeConnector("GITHUB:A", ConnectorKind.GitHub)));
        Assert.Contains("unique", error.Message, StringComparison.Ordinal);
    }

    private static ConnectorHost Host(DateTimeOffset now, params ITwinConnector[] connectors)
        => new(connectors, new ManualClock(now), NullLogger<ConnectorHost>.Instance);
}

public sealed class SourceConnectorTests
{
    private static IOptions<PollingOptions> Options(int github = 600) => Microsoft.Extensions.Options.Options.Create(new PollingOptions { GitHubPollSeconds = github, GitHubBoardPollSeconds = 60, OctopusPollSeconds = 5, AzurePollSeconds = 5, ProbeIntervalSeconds = 5 });

    [Fact]
    public void TheCmdemo1InstancesKeepThePollingIntervalsAndFloorsTheTwinAlwaysUsed()
    {
        var drift = new FakeDrift();
        var github = new GitHubConnector(new FakeGitHub(), new FakeRateLimits(), drift, Options(), PlatformDefinition.Default);
        Assert.Equal("github:cmdemo1", github.Descriptor.InstanceId);
        Assert.Equal("clearmeasure-aisf-sample-apps", github.Descriptor.Scope);
        Assert.Equal([("repositories", 600), ("board", 180)], github.Schedules.Select(s => (s.Name, (int)s.Interval.TotalSeconds)));
        Assert.Equal(20, new OctopusConnector(new FakeOctopus(), drift, Options(), PlatformDefinition.Default).Schedules.Single().Interval.TotalSeconds);
        Assert.Equal(30, new AzureConnector(new FakeAzure(), drift, Options(), PlatformDefinition.Default).Schedules.Single().Interval.TotalSeconds);
        Assert.Equal(20, new ProbeConnector(new FakeProbes(), drift, Options(), PlatformDefinition.Default).Schedules.Single().Interval.TotalSeconds);
        Assert.Equal("https://clearmeasure.octopus.app/Spaces-355", new OctopusConnector(new FakeOctopus(), drift, Options(), PlatformDefinition.Default).Descriptor.Scope);
    }

    [Fact]
    public async Task EverySourcePollRunsDriftAfterwardsButBackfillDoesNot()
    {
        var drift = new FakeDrift();
        var octopus = new FakeOctopus();
        var connector = new OctopusConnector(octopus, drift, Options(), PlatformDefinition.Default);
        await connector.PollAsync("poll", default);
        Assert.Equal([false], octopus.Syncs);
        Assert.Equal(1, drift.Evaluations);
        await connector.BackfillAsync(default);
        Assert.Equal([false, true], octopus.Syncs);
        Assert.Equal(1, drift.Evaluations);

        var probes = new FakeProbes();
        await new ProbeConnector(probes, drift, Options(), PlatformDefinition.Default).PollAsync("probe", default);
        await new AzureConnector(new FakeAzure(), drift, Options(), PlatformDefinition.Default).PollAsync("poll", default);
        Assert.Equal(1, probes.Runs);
        Assert.Equal(3, drift.Evaluations);
    }

    [Fact]
    public async Task GitHubBackoffSkipsTwoOfEveryThreePolls()
    {
        var gitHub = new FakeGitHub();
        var connector = new GitHubConnector(gitHub, new FakeRateLimits { Backoff = true }, new FakeDrift(), Options(), PlatformDefinition.Default);
        for (var i = 0; i < 6; i++)
        {
            await connector.PollAsync(GitHubConnector.Repositories, default);
        }
        Assert.Equal([false, false], gitHub.Syncs);
    }

    [Fact]
    public async Task APausedGitHubDefersTheFullBackfillUntilItAnswersAgain()
    {
        var gitHub = new FakeGitHub();
        var limits = new FakeRateLimits { Paused = true };
        var connector = new GitHubConnector(gitHub, limits, new FakeDrift(), Options(), PlatformDefinition.Default);

        await connector.PollAsync(GitHubConnector.Repositories, default);
        Assert.Empty(gitHub.Syncs);

        limits.Paused = false;
        await connector.PollAsync(GitHubConnector.Repositories, default);
        await connector.PollAsync(GitHubConnector.Repositories, default);
        Assert.Equal([true, false], gitHub.Syncs);
    }

    [Fact]
    public async Task TheBoardScheduleOnlySyncsTheBoard()
    {
        var gitHub = new FakeGitHub();
        var drift = new FakeDrift();
        await new GitHubConnector(gitHub, new FakeRateLimits(), drift, Options(), PlatformDefinition.Default).PollAsync(GitHubConnector.Board, default);
        Assert.Equal(1, gitHub.BoardSyncs);
        Assert.Empty(gitHub.Syncs);
        Assert.Equal(0, drift.Evaluations);
    }

    [Fact]
    public async Task TheBackfillReportKeepsItsShapeAndNotes()
    {
        var drift = new FakeDrift();
        var host = new ConnectorHost(
        [
            new GitHubConnector(new FakeGitHub(), new FakeRateLimits(), drift, Options(), PlatformDefinition.Default),
            new OctopusConnector(new FakeOctopus { Fail = "Octopus answered 503" }, drift, Options(), PlatformDefinition.Default),
            new AzureConnector(new FakeAzure(), drift, Options(), PlatformDefinition.Default),
            new ProbeConnector(new FakeProbes(), drift, Options(), PlatformDefinition.Default)
        ], TimeProvider.System, NullLogger<ConnectorHost>.Instance);
        using var coordinator = new BackfillCoordinator(host, drift, new NullRealtime(), TimeProvider.System);

        var report = await coordinator.RebuildAllAsync("test", CancellationToken.None);

        Assert.Equal((true, false, true, true), (report.GitHubOk, report.OctopusOk, report.AzureOk, report.ProbesOk));
        Assert.Equal(["Trigger: test", "Octopus: Octopus answered 503"], report.Notes);
        Assert.Equal(1, drift.Evaluations);
    }

    private sealed class FakeGitHub : IGitHubSyncService
    {
        public List<bool> Syncs { get; } = [];
        public int BoardSyncs { get; private set; }
        public Task SyncAsync(bool fullBackfill, CancellationToken ct) { Syncs.Add(fullBackfill); return Task.CompletedTask; }
        public Task SyncBoardOnlyAsync(CancellationToken ct) { BoardSyncs++; return Task.CompletedTask; }
        public Task SyncRepositoryAsync(string repositoryName, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<WebhookRegistrationStatus>> EnsureWebhooksRegisteredAsync(string twinPublicBaseUrl, CancellationToken ct) => Task.FromResult<IReadOnlyList<WebhookRegistrationStatus>>([]);
    }

    private sealed class FakeRateLimits : IGitHubRateLimitProvider
    {
        public bool Paused { get; set; }
        public bool Backoff { get; set; }
        public GitHubRateLimitStatus GetStatus() => throw new NotSupportedException();
        public bool IsRestPaused(out string reason) { reason = Paused ? "paused" : ""; return Paused; }
        public bool IsRestBackoff() => Backoff;
    }

    private sealed class FakeOctopus : IOctopusSyncService
    {
        public string? Fail { get; set; }
        public List<bool> Syncs { get; } = [];
        public Task SyncAsync(bool fullBackfill, CancellationToken ct)
        {
            if (Fail is not null) throw new HttpRequestException(Fail);
            Syncs.Add(fullBackfill);
            return Task.CompletedTask;
        }
        public Task<WebhookRegistrationStatus> EnsureSubscriptionRegisteredAsync(string twinPublicBaseUrl, CancellationToken ct) => Task.FromResult(new WebhookRegistrationStatus());
    }

    private sealed class FakeAzure : IAzureSyncService
    {
        public Task SyncAsync(bool fullBackfill, CancellationToken ct) => Task.CompletedTask;
        public Task<WebhookRegistrationStatus> TryEnsureEventGridSubscriptionsAsync(string twinPublicBaseUrl, CancellationToken ct) => Task.FromResult(new WebhookRegistrationStatus());
    }

    private sealed class FakeProbes : IHealthProbeService
    {
        public int Runs { get; private set; }
        public Task ProbeAllAsync(CancellationToken ct) { Runs++; return Task.CompletedTask; }
    }
}

internal sealed class FakeDrift : IDriftReconciliation
{
    public int Evaluations { get; private set; }
    public Task<IReadOnlyList<DriftFinding>> EvaluateAsync(CancellationToken ct) { Evaluations++; return Task.FromResult<IReadOnlyList<DriftFinding>>([]); }
}

internal sealed class FakeConnector(
    string id, ConnectorKind kind, string? fail = null, TimeSpan? interval = null, string systemId = "test", string scope = "scope") : ITwinConnector
{
    private int _polls;
    private int _backfills;
    public string? Fail { get; set; } = fail;
    public ConnectorPollResult Result { get; init; } = ConnectorPollResult.Done;
    public int Polls => Volatile.Read(ref _polls);
    public int Backfills => Volatile.Read(ref _backfills);
    public ConnectorDescriptor Descriptor { get; } = new(id, kind, systemId, scope);
    public IReadOnlyList<ConnectorSchedule> Schedules { get; } = [new("poll", interval ?? TimeSpan.FromMinutes(1))];

    public Task<ConnectorPollResult> PollAsync(string scheduleName, CancellationToken ct)
    {
        Interlocked.Increment(ref _polls);
        return Fail is null ? Task.FromResult(Result) : throw new InvalidOperationException(Fail);
    }

    public Task<ConnectorPollResult> BackfillAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _backfills);
        return Fail is null ? Task.FromResult(Result) : throw new InvalidOperationException(Fail);
    }
}

/// <summary>The twin host lists its connector instances and their health.</summary>
[Collection(SqlServerTests.Name)]
public sealed class ConnectorApiTests(SqlServerFixture sql)
{
    [Fact]
    public async Task TheTwinListsItsFourCmdemo1ConnectorsBehindTheKey()
    {
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync());
        using var client = app.CreateAuthedClient();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

        var connectors = await client.GetFromJsonAsync<JsonElement>("/api/connectors", json);
        Assert.Equal(["github:cmdemo1", "octopus:cmdemo1", "azure:cmdemo1", "probes:cmdemo1"], connectors.EnumerateArray().Select(c => c.GetProperty("instanceId").GetString()));
        Assert.All(connectors.EnumerateArray(), c => Assert.Equal("cmdemo1", c.GetProperty("systemId").GetString()));

        using var anonymous = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/connectors")).StatusCode);

        using var init = Mcp("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1.0"}}}""");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(init)).StatusCode);
        using var call = Mcp("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_connector_health","arguments":{}}}""");
        var response = await client.SendAsync(call);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("octopus:cmdemo1", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private static HttpRequestMessage Mcp(string payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        return request;
    }
}

internal sealed class NullRealtime : IRealtimeEventPublisher
{
    public Task PublishEventAsync(ObservedEvent observedEvent, CancellationToken ct) => Task.CompletedTask;
    public Task PublishStateRefreshedAsync(string reason, DateTimeOffset at, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>ADR-066: the reconciliation backfill opens the history window around Octopus and GitHub backfills only.</summary>
public sealed class HistoryBackfillServiceTests
{
    [Fact]
    public async Task ItBackfillsOctopusAndGitHubInsideTheWindowAndClosesIt()
    {
        var now = DateTimeOffset.Parse("2026-12-06T16:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var window = new HistoryBackfillWindow();
        var octopus = new WindowConnector("octopus:a", ConnectorKind.Octopus, window);
        var github = new WindowConnector("github:a", ConnectorKind.GitHub, window);
        var azure = new WindowConnector("azure:a", ConnectorKind.Azure, window);
        var host = new ConnectorHost([octopus, github, azure], new ManualClock(now), NullLogger<ConnectorHost>.Instance);
        var service = new HistoryBackfillService(host, window, new NullRealtime(), new ManualClock(now));

        var report = await service.StartOrJoin(days: 14);

        Assert.Equal(now.AddDays(-14), octopus.SeenSince);
        Assert.Equal(now.AddDays(-14), github.SeenSince);
        Assert.Equal(0, azure.Backfills);
        Assert.Null(window.Since);
        Assert.Equal(2, report.Sources.Count);
        Assert.All(report.Sources, s => Assert.True(s.Succeeded));
        Assert.Equal(["github:a", "octopus:a"], report.Sources.Select(s => s.Id).Order(StringComparer.Ordinal));
        Assert.Equal(["GitHub", "Octopus"], report.Sources.Select(s => s.Kind).Order(StringComparer.Ordinal));
        Assert.All(report.Sources, s => Assert.Null(s.Error));
        Assert.Equal(now.AddDays(-14), report.Since);
        Assert.Equal(now, report.StartedAt);
        Assert.Equal(now, report.FinishedAt);
        Assert.Same(report, service.LastReport);

        // Days are bounded, and a second run is the same request again (the sources dedupe what it re-reads).
        var clamped = await service.StartOrJoin(days: 1000);
        Assert.Equal(HistoryBackfillService.MaxDays, clamped.Days);
        Assert.Equal(2, octopus.Backfills);
    }

    private sealed class WindowConnector(string id, ConnectorKind kind, HistoryBackfillWindow window) : ITwinConnector
    {
        public DateTimeOffset? SeenSince { get; private set; }
        public int Backfills { get; private set; }
        public ConnectorDescriptor Descriptor { get; } = new(id, kind, "test", "scope");
        public IReadOnlyList<ConnectorSchedule> Schedules { get; } = [new("poll", TimeSpan.FromMinutes(1))];
        public Task<ConnectorPollResult> PollAsync(string scheduleName, CancellationToken ct) => Task.FromResult(ConnectorPollResult.Done);
        public Task<ConnectorPollResult> BackfillAsync(CancellationToken ct)
        {
            Backfills++;
            SeenSince ??= window.Since;
            return Task.FromResult(ConnectorPollResult.Done);
        }
    }
}
