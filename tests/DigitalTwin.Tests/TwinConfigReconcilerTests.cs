using DigitalTwin.Application.Workers;
using DigitalTwin.Application.Services;
using System.Net;
using System.Text;
using DigitalTwin.Application.Configuration;
using DigitalTwin.Core.Configuration;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Systems;
using DigitalTwin.GitHub;
using DigitalTwin.Persistence;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#77: the twin config reconciler reads the latest revision, keeps the last good config and plans adds and retirements.</summary>
public sealed class TwinConfigReconcilerTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 20, 0, 0, TimeSpan.Zero);
    private static readonly TwinConfigRevision First = new("aaa111", "jpalermo", Now.AddDays(-2));
    private static readonly TwinConfigRevision Second = new("bbb222", "someone", Now.AddHours(-1));

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "twin-config-" + Guid.NewGuid().ToString("N"));
    private readonly FakeSource _source = new();
    private EfTwinStore _store = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        var options = new DbContextOptionsBuilder<TwinDbContext>().UseSqlite($"Data Source={Path.Combine(_directory, "twin.db")}").Options;
        var factory = new Factory(options);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
        }
        _store = new EfTwinStore(factory, "cmdemo1");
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
    public void ThePlanAddsConfiguredSystemsAndRetiresOnesNoLongerConfigured()
    {
        var plan = TwinConfigReconciliation.Plan(["cmdemo1", "old"], ["CMDEMO1", "contoso"]);

        Assert.Equal(["contoso"], plan.Added);
        Assert.Equal(["old"], plan.Retired);
        Assert.Equal(["cmdemo1"], plan.Kept);
        Assert.False(plan.InSync);
        Assert.True(TwinConfigReconciliation.Plan(["cmdemo1"], ["cmdemo1"]).InSync);
    }

    [Fact]
    public async Task AValidRevisionMatchingTheRunningSystemsIsInSyncAndSurvivesARestart()
    {
        _source.Next = Snapshot(First, "cmdemo1");

        using (var reconciler = Reconciler(Single()))
        {
            var status = await reconciler.RunAsync(CancellationToken.None);

            Assert.Equal("in-sync", status.State);
            Assert.Equal(First, status.LastGood);
            var system = Assert.Single(status.Systems);
            Assert.Equal("cmdemo1", system.SystemId);
            Assert.Equal(First, system.AddedIn);
            Assert.Equal("cmdemo1.system.json", system.File);
            Assert.Equal(("jpalermo", Now.AddDays(-2)), (system.AddedIn!.Author, system.AddedIn.At));
            Assert.Equal(Now, status.CheckedAt);
        }

        using var restarted = Reconciler(Single());
        var stored = await restarted.GetStatusAsync(CancellationToken.None);
        Assert.Equal("not-checked", stored.State);
        Assert.Equal(First, stored.LastGood);
        Assert.Equal("cmdemo1", Assert.Single(stored.Systems).SystemId);
    }

    [Fact]
    public async Task AddingASystemShowsWhichRevisionAddedItAndPlansIt()
    {
        _source.Next = Snapshot(Second, "cmdemo1", "contoso");
        using var reconciler = Reconciler(Single());

        var status = await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal("pending", status.State);
        Assert.Equal(["contoso"], status.Plan!.Added);
        Assert.Empty(status.Retired);
        Assert.Equal(Second, status.Systems.Single(s => s.SystemId == "contoso").AddedIn);
        Assert.Equal(First, status.Systems.Single(s => s.SystemId == "cmdemo1").AddedIn);
    }

    [Fact]
    public async Task ARemovedSystemIsRetiredAtOnceAndComesBackWhenItIsConfiguredAgain()
    {
        _source.Next = Snapshot(Second, "cmdemo1");
        using var reconciler = Reconciler(SystemFixtures.TwoSystems());

        var status = await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal("in-sync", status.State);
        Assert.Equal(["contoso"], status.Plan!.Retired);
        Assert.Equal(["contoso"], status.Retired);
        Assert.True(_lifecycle.IsRetired("CONTOSO"));
        Assert.False(_lifecycle.IsRetired("cmdemo1"));

        _source.Next = Snapshot(Second, "cmdemo1", "contoso");
        var restored = await reconciler.RunAsync(CancellationToken.None);

        Assert.Empty(restored.Retired);
        Assert.False(_lifecycle.IsRetired("contoso"));
    }

    [Fact]
    public async Task AStoredRetirementAppliesAtStartupBeforeGitHubIsRead()
    {
        _source.Next = Snapshot(Second, "cmdemo1");
        using (var first = Reconciler(SystemFixtures.TwoSystems()))
        {
            await first.RunAsync(CancellationToken.None);
        }

        _source.Next = null;
        using var restarted = Reconciler(SystemFixtures.TwoSystems());
        var status = await restarted.ApplyStoredAsync(CancellationToken.None);

        Assert.Equal("not-checked", status.State);
        Assert.Equal(["contoso"], status.Retired);
        Assert.True(_lifecycle.IsRetired("contoso"));
    }

    [Fact]
    public async Task ARevisionWithoutThePrimarySystemIsRejectedAndNothingIsRetired()
    {
        _source.Next = Snapshot(Second, "contoso");
        using var reconciler = Reconciler(SystemFixtures.TwoSystems());

        var status = await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal("rejected", status.State);
        Assert.Contains(status.Problems, p => p.Contains("'cmdemo1' cannot be removed", StringComparison.Ordinal));
        Assert.Null(status.LastGood);
        Assert.Empty(_lifecycle.Retired);
    }

    [Fact]
    public void ThePrimaryAndUnknownSystemsAreNeverRetired()
    {
        var lifecycle = new SystemLifecycle(SystemFixtures.TwoSystems());

        Assert.Equal(["contoso"], lifecycle.Apply(["cmdemo1", "contoso", "nope"]));
        Assert.False(lifecycle.IsRetired(null));
    }

    [Fact]
    public async Task AnInvalidRevisionIsRejectedNamingTheConnectorAndTheLastGoodConfigStays()
    {
        using var reconciler = Reconciler(Single());
        _source.Next = Snapshot(First, "cmdemo1");
        await reconciler.RunAsync(CancellationToken.None);

        _source.Next = Snapshot(Second, "cmdemo1") with
        {
            Files = [new TwinSystemConfig("cmdemo1.system.json",
                """{"system":"cmdemo1","platform":"cmdemo1.platform.json","connectors":[{"id":"github:cmdemo1","kind":"github","credentialSecret":"ghp_notareference"}]}""")]
        };
        var status = await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal("rejected", status.State);
        Assert.Equal(Second, status.Rejected);
        Assert.Equal(First, status.LastGood);
        Assert.Contains(status.Problems, p => p.Contains("github:cmdemo1", StringComparison.Ordinal));
        Assert.Equal(First, (await Reconciler(Single()).GetStatusAsync(CancellationToken.None)).LastGood);
    }

    [Fact]
    public async Task WhenTheConfigCannotBeReadTheLastGoodConfigStays()
    {
        using var reconciler = Reconciler(Single());
        _source.Next = Snapshot(First, "cmdemo1");
        await reconciler.RunAsync(CancellationToken.None);

        _source.Next = null;
        var status = await reconciler.RunAsync(CancellationToken.None);

        Assert.Equal("unreachable", status.State);
        Assert.Equal(First, status.LastGood);
        Assert.True(status.Plan!.InSync);
    }

    [Fact]
    public async Task BeforeAnyGoodConfigNothingIsPlanned()
    {
        using var reconciler = Reconciler(Single());

        var status = await reconciler.GetStatusAsync(CancellationToken.None);

        Assert.Equal("not-checked", status.State);
        Assert.Null(status.LastGood);
        Assert.Null(status.Plan);
        Assert.Empty(status.Systems);
    }

    [Fact]
    public async Task TheGitHubSourceReadsTheLatestRevisionItsFilesAndWhoAddedEachSystem()
    {
        var github = new StubGitHub();
        var source = new GitHubTwinConfigSource(Client(github), Single());

        var snapshot = await source.ReadAsync(CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.Equal(new TwinConfigRevision("head123", "jpalermo", Now, 140, "merger-one"), snapshot.Revision);
        Assert.Equal(140, snapshot.Revision.PullRequest);
        Assert.Equal("merger-one", snapshot.Revision.MergedBy);
        Assert.Equal(["cmdemo1.system.json", "contoso.system.json"], snapshot.Files.Select(f => f.File));
        Assert.Equal("""{"systemSlug":"contoso"}""", snapshot.Platforms["docs/platforms/contoso.platform.json"]);
        Assert.Equal(new TwinConfigRevision("first-contoso", "Someone Else", Now.AddDays(-3)), snapshot.AddedIn["contoso.system.json"]);
        // A commit GitHub cannot match to a merged pull request keeps its author only.
        Assert.Equal(new TwinConfigRevision("first-cmdemo1", "jpalermo", Now.AddDays(-5)), snapshot.AddedIn["cmdemo1.system.json"]);
        Assert.Empty(TwinConfigValidator.Validate(snapshot.Files, p => snapshot.Platforms.GetValueOrDefault(p)));
        Assert.DoesNotContain(github.Paths, p => p.Contains("README", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheGitHubSourceReturnsNothingWhenGitHubCannotBeRead()
    {
        var source = new GitHubTwinConfigSource(Client(new StubGitHub { Down = true }), Single());

        Assert.Null(await source.ReadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task TheHostedServiceRunsTheReconcilerOnItsScheduleAndKeepsGoingAfterAFailure()
    {
        var flaky = new FlakySource(Snapshot(First, "cmdemo1"));
        using var reconciler = new TwinConfigReconciler(flaky, _store, Single(), new SystemLifecycle(Single()), new ManualClock(Now));
        using var service = new TwinConfigHostedService(reconciler, Options.Create(new PollingOptions { EnableBackgroundWorkers = true }),
            TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<TwinConfigHostedService>.Instance,
            TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(20));

        await service.StartAsync(CancellationToken.None);
        await TwinAppFactory.WaitUntilAsync(async () => (await reconciler.GetStatusAsync(CancellationToken.None)).State == "in-sync",
            TimeSpan.FromSeconds(10), "the reconciler runs again after a failed run");
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(1, flaky.Failures);
    }

    [Fact]
    public async Task TheHostedServiceDoesNothingWithBackgroundWorkersOff()
    {
        _source.Next = Snapshot(First, "cmdemo1");
        using var reconciler = Reconciler(Single());
        using var service = new TwinConfigHostedService(reconciler, Options.Create(new PollingOptions { EnableBackgroundWorkers = false }),
            TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<TwinConfigHostedService>.Instance,
            TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(20));

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal("not-checked", (await reconciler.GetStatusAsync(CancellationToken.None)).State);
    }

    private SystemLifecycle _lifecycle = null!;

    private TwinConfigReconciler Reconciler(SystemRegistry registry)
    {
        _lifecycle = new SystemLifecycle(registry);
        return new(_source, _store, registry, _lifecycle, new ManualClock(Now));
    }

    private static SystemRegistry Single() => new([PlatformDefinition.Cmdemo1()]);

    private static TwinConfigSnapshot Snapshot(TwinConfigRevision revision, params string[] systems)
        => new(
            revision,
            [.. systems.Select(s => new TwinSystemConfig($"{s}.system.json", $$"""{"system":"{{s}}","platform":"{{s}}.platform.json","connectors":[]}"""))],
            systems.ToDictionary(s => $"{s}.platform.json", s => $$"""{"systemSlug":"{{s}}"}"""),
            systems.ToDictionary(s => $"{s}.system.json", s => s == "cmdemo1" ? First : revision));

    private static GitHubApiClient Client(HttpMessageHandler handler)
        => new(new HttpFactory(handler), Options.Create(new GitHubOptions()), new ManualClock(Now), PlatformDefinition.Cmdemo1());

    /// <summary>Fails its first read, then returns the snapshot.</summary>
    private sealed class FlakySource(TwinConfigSnapshot snapshot) : ITwinConfigSource
    {
        public int Failures { get; private set; }

        public Task<TwinConfigSnapshot?> ReadAsync(CancellationToken ct)
        {
            if (Failures == 0)
            {
                Failures++;
                throw new HttpRequestException("GitHub is down");
            }
            return Task.FromResult<TwinConfigSnapshot?>(snapshot);
        }
    }

    private sealed class FakeSource : ITwinConfigSource
    {
        public TwinConfigSnapshot? Next { get; set; }

        public Task<TwinConfigSnapshot?> ReadAsync(CancellationToken ct) => Task.FromResult(Next);
    }

    private sealed class StubGitHub : HttpMessageHandler
    {
        public bool Down { get; init; }
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            Paths.Add(path);
            var body = Down ? null : Respond(Uri.UnescapeDataString(path));
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }

        private static string? Respond(string path)
        {
            const string repo = "/repos/clearmeasure-aisf-sample-apps/cmdemo1-digitaltwin/";
            return path switch
            {
                _ when path.StartsWith(repo + "commits?path=twin-config&", StringComparison.Ordinal) => Commits(("head123", "jpalermo", null, Now)),
                _ when path.StartsWith(repo + "commits?path=twin-config/systems/cmdemo1", StringComparison.Ordinal)
                    => Commits(("head123", "jpalermo", null, Now), ("first-cmdemo1", "jpalermo", null, Now.AddDays(-5))),
                _ when path.StartsWith(repo + "commits?path=twin-config/systems/contoso", StringComparison.Ordinal)
                    => Commits(("first-contoso", null, "Someone Else", Now.AddDays(-3))),
                _ when path == repo + "commits/head123/pulls"
                    => """[{"number":139,"merged_at":null},{"number":140,"merged_at":"2026-12-05T20:00:00Z"}]""",
                _ when path == repo + "pulls/140" => """{"number":140,"merged_by":{"login":"merger-one"}}""",
                _ when path == repo + "commits/first-contoso/pulls" => "[]",
                _ when path == repo + "contents/twin-config/systems?ref=head123"
                    => """[{"name":"README.md"},{"name":"contoso.system.json"},{"name":"cmdemo1.system.json"}]""",
                _ when path == repo + "contents/twin-config/systems/cmdemo1.system.json?ref=head123"
                    => File("""{"system":"cmdemo1","platform":"docs/platforms/cmdemo1.platform.json","connectors":[]}"""),
                _ when path == repo + "contents/twin-config/systems/contoso.system.json?ref=head123"
                    => File("""{"system":"contoso","platform":"docs/platforms/contoso.platform.json","connectors":[]}"""),
                _ when path == repo + "contents/docs/platforms/cmdemo1.platform.json?ref=head123" => File("""{"systemSlug":"cmdemo1"}"""),
                _ when path == repo + "contents/docs/platforms/contoso.platform.json?ref=head123" => File("""{"systemSlug":"contoso"}"""),
                _ => null
            };
        }

        private static string File(string content)
        {
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(content));
            return $$"""{"content":"{{encoded[..10]}}\n{{encoded[10..]}}"}""";
        }

        private static string Commits(params (string Sha, string? Login, string? Name, DateTimeOffset At)[] commits)
            => "[" + string.Join(",", commits.Select(Commit)) + "]";

        private static string Commit((string Sha, string? Login, string? Name, DateTimeOffset At) c)
            => System.Text.Json.JsonSerializer.Serialize(new
            {
                sha = c.Sha,
                author = c.Login is null ? null : new { login = c.Login },
                commit = new { author = new { name = c.Name ?? c.Login }, committer = new { date = c.At } }
            });
    }

    private sealed class HttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Factory(DbContextOptions<TwinDbContext> options) : IDbContextFactory<TwinDbContext>
    {
        public TwinDbContext CreateDbContext() => new(options);
    }
}
