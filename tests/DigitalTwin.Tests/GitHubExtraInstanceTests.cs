using System.Net;
using System.Text;
using System.Text.Json;
using DigitalTwin.Application.Connectors;
using DigitalTwin.Application.Services;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Projections;
using DigitalTwin.GitHub;
using DigitalTwin.Persistence;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#78 slice 5: an extra GitHub connector instance polls its own system's repositories with scoped keys.</summary>
public sealed class GitHubExtraInstanceTests : IAsyncLifetime, IAsyncDisposable
{
    private static readonly DateTimeOffset At = new(2026, 12, 5, 7, 0, 0, TimeSpan.Zero);
    private static readonly ConnectorInstanceDefinition ContosoGitHub = new("github:contoso", ConnectorKind.GitHub, "contoso", "github-token-contoso", "webhook-secret-contoso");

    private SqliteConnection _connection = null!;
    private EfTwinStore _store = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        var factory = new DbFactory(new DbContextOptionsBuilder<TwinDbContext>().UseSqlite(_connection).Options);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
        }
        _store = new EfTwinStore(factory);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    async ValueTask IAsyncDisposable.DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public void AGitHubExtraNeedsBothSecretNames()
    {
        var catalog = new ConnectorInstanceCatalog(SystemFixtures.TwoSystems(), [ContosoGitHub]);

        Assert.Equal([ContosoGitHub.Id], catalog.Extras.Select(e => e.Id));
        var error = Assert.Throws<InvalidOperationException>(() => new ConnectorInstanceCatalog(SystemFixtures.TwoSystems(), [ContosoGitHub with { WebhookSecret = null }]));
        Assert.Contains("webhookSecret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExtraGitHubInstanceJournalsOnlyScopedFactsFromItsOwnOrganization()
    {
        var api = new StubGitHub();
        var capture = new CapturingPublisher();

        await new GitHubInstanceSync(Sync(api, capture, "token"), new GitHubInstanceScope("github:contoso")).SyncAsync(false, CancellationToken.None);

        var facts = capture.All();
        Assert.NotEmpty(facts);
        Assert.All(facts, f => Assert.StartsWith("github:contoso|", f.IdempotencyKey, StringComparison.Ordinal));
        Assert.DoesNotContain(facts, StateObservations.IsStateEvent);
        Assert.All(api.RestPaths, p => Assert.StartsWith("/repos/contoso-retail/", p, StringComparison.Ordinal));
        Assert.Equal("ok", (await _store.GetCursorsAsync(CancellationToken.None)).Single(c => c.SourceKey == "github:contoso").Status);
    }

    [Fact]
    public async Task AnExtraGitHubInstanceWithoutItsTokenFailsWithTheReason()
    {
        var sync = new GitHubInstanceSync(Sync(new StubGitHub(), new CapturingPublisher(), ""), new GitHubInstanceScope("github:contoso"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncAsync(false, CancellationToken.None));

        Assert.Equal("github:contoso: its credential secret is not configured.", error.Message);
        Assert.Equal("error", (await _store.GetCursorsAsync(CancellationToken.None)).Single(c => c.SourceKey == "github:contoso").Status);
    }

    [Fact]
    public async Task AnExtraGitHubInstanceSkipsTheBoardAndWebhooks()
    {
        var api = new StubGitHub();
        var sync = new GitHubInstanceSync(Sync(api, new CapturingPublisher(), "token"), new GitHubInstanceScope("github:contoso"));

        await sync.SyncBoardOnlyAsync(CancellationToken.None);
        var hooks = await sync.EnsureWebhooksRegisteredAsync("https://twin.example", CancellationToken.None);

        Assert.Empty(hooks);
        Assert.Equal(0, api.Calls);
    }

    [Fact]
    public async Task AnExtraGitHubConnectorUsesItsIdAndEvaluatesNoDrift()
    {
        var connector = new GitHubConnector(new CountingGitHub(), new NoLimits(), NoDriftReconciliation.Instance, Options.Create(new PollingOptions()),
            PlatformDefinitionTests.Contoso(), ContosoGitHub);

        await connector.PollAsync(GitHubConnector.Repositories, CancellationToken.None);

        Assert.Equal("github:contoso", connector.Descriptor.InstanceId);
        Assert.Empty(await NoDriftReconciliation.Instance.EvaluateAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AHistoryBackfillPagesPullRequestsBackToItsWindowAndAPollReadsNone()
    {
        // ADR-066: 120 pull requests, one updated every hour, newest first, 50 a page. A 70-hour window reads two pages and
        // publishes the 70 inside it (the poll's own batch query returns none here); a backfill outside a window pages nothing.
        var api = new PagedPullRequests(At, 120);
        var window = new HistoryBackfillWindow();
        var capture = new CapturingPublisher();
        using (window.Open(At.AddHours(-69.5)))
        {
            await Sync(api, capture, "token", window).SyncAsync(true, CancellationToken.None);
        }
        var repo = PlatformDefinitionTests.Contoso().GitHub.ObservedRepositories[0];
        Assert.Equal(2, api.Pages(repo));
        var published = capture.All().Where(e => e.SubjectType == "source-change").Select(e => e.SubjectId).ToHashSet();
        Assert.Contains($"{repo}#0", published);
        Assert.Contains($"{repo}#69", published);
        Assert.DoesNotContain($"{repo}#70", published);

        var none = new PagedPullRequests(At, 120);
        await Sync(none, new CapturingPublisher(), "token", window).SyncAsync(true, CancellationToken.None);
        Assert.Equal(0, none.Pages(repo));
    }

    private GitHubSyncService Sync(HttpMessageHandler api, CapturingPublisher capture, string token, HistoryBackfillWindow? history = null)
    {
        var clock = new ManualClock(At);
        var options = Options.Create(new GitHubOptions { Token = token });
        var contoso = PlatformDefinitionTests.Contoso();
        var client = new GitHubApiClient(new HttpFactory(api), options, clock, contoso);
        return new GitHubSyncService(client, _store, new StateObservationPublisher(capture, _store, clock), new ObservedEventIntake(capture, _store, clock),
            options, clock, NullLogger<GitHubSyncService>.Instance, contoso, history);
    }

    /// <summary>GraphQL answers for pull request history pages (cursor = number of items already read); everything else is empty.</summary>
    private sealed class PagedPullRequests(DateTimeOffset now, int count) : HttpMessageHandler
    {
        private readonly Dictionary<string, int> _pages = new(StringComparer.Ordinal);

        public int Pages(string repo) => _pages.GetValueOrDefault(repo);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path.EndsWith("/actions/runs", StringComparison.Ordinal) ? PipelineFixtures.Read("runs-build.json")
                : path.EndsWith("/issues", StringComparison.Ordinal) ? "[]" : """{"data":{}}""";
            if (path.EndsWith("/graphql", StringComparison.Ordinal) && request.Content is not null)
            {
                var query = JsonElement.Parse(await request.Content.ReadAsStringAsync(cancellationToken)).GetProperty("query").GetString()!;
                if (query.Contains("pageInfo", StringComparison.Ordinal))
                {
                    var repo = System.Text.RegularExpressions.Regex.Match(query, "name: \"([^\"]+)\"").Groups[1].Value;
                    _pages[repo] = _pages.GetValueOrDefault(repo) + 1;
                    var after = System.Text.RegularExpressions.Regex.Match(query, "after: \"(\\d+)\"");
                    var skip = after.Success ? int.Parse(after.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
                    var take = Math.Max(0, Math.Min(50, count - skip));
                    var nodes = Enumerable.Range(skip, take).Select(i => new
                    {
                        number = i,
                        title = $"PR {i}",
                        url = $"https://x/{i}",
                        state = "MERGED",
                        headRefName = $"b{i}",
                        baseRefName = "main",
                        createdAt = (now - TimeSpan.FromHours(i + 1)).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                        updatedAt = (now - TimeSpan.FromHours(i)).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                        mergedAt = (now - TimeSpan.FromHours(i)).ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                        author = new { login = "dev", __typename = "User" },
                        mergeCommit = new { oid = $"abc{i}" }
                    }).ToList();
                    body = JsonSerializer.Serialize(new { data = new { repository = new { pullRequests = new { pageInfo = new { hasNextPage = skip + take < count, endCursor = (skip + take).ToString(System.Globalization.CultureInfo.InvariantCulture) }, nodes } } } });
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class StubGitHub : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<string> RestPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var path = request.RequestUri!.AbsolutePath;
            if (!path.EndsWith("/graphql", StringComparison.Ordinal))
            {
                RestPaths.Add(path);
            }
            var body = path.EndsWith("/actions/runs", StringComparison.Ordinal) ? PipelineFixtures.Read("runs-build.json") : """{"data":{}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class HttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class DbFactory(DbContextOptions<TwinDbContext> options) : IDbContextFactory<TwinDbContext>
    {
        public TwinDbContext CreateDbContext() => new(options);
    }

    private sealed class CapturingPublisher : IIntakePublisher
    {
        private readonly List<RawIntakeEvent> _raw = [];

        public Task<IntakeReceipt> CaptureAsync(RawIntakeEvent rawEvent, CancellationToken ct)
        {
            _raw.Add(rawEvent);
            return Task.FromResult(new IntakeReceipt(rawEvent.Id, rawEvent.Body.Length));
        }

        public List<ObservedEvent> All()
            => [.. _raw.Where(r => r.Kind == IntakeKind.ObservedBatch)
                .SelectMany(r => JsonSerializer.Deserialize<List<ObservedEvent>>(r.Body, IntakeJson.Options) ?? [])];
    }

    private sealed class CountingGitHub : IGitHubSyncService
    {
        public Task SyncAsync(bool fullBackfill, CancellationToken ct) => Task.CompletedTask;
        public Task SyncBoardOnlyAsync(CancellationToken ct) => Task.CompletedTask;
        public Task SyncRepositoryAsync(string repositoryName, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<WebhookRegistrationStatus>> EnsureWebhooksRegisteredAsync(string twinPublicBaseUrl, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<WebhookRegistrationStatus>>([]);
    }

    private sealed class NoLimits : IGitHubRateLimitProvider
    {
        public GitHubRateLimitStatus GetStatus() => throw new NotSupportedException();
        public bool IsRestPaused(out string reason) { reason = ""; return false; }
        public bool IsRestBackoff() => false;
    }
}
