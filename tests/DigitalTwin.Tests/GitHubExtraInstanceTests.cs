using System.Net;
using System.Text;
using System.Text.Json;
using DigitalTwin.Application.Connectors;
using DigitalTwin.Application.Services;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Hierarchy;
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

    private GitHubSyncService Sync(StubGitHub api, CapturingPublisher capture, string token)
    {
        var clock = new ManualClock(At);
        var options = Options.Create(new GitHubOptions { Token = token });
        var contoso = PlatformDefinitionTests.Contoso();
        var client = new GitHubApiClient(new HttpFactory(api), options, clock, contoso);
        return new GitHubSyncService(client, _store, new StateObservationPublisher(capture, _store, clock), new ObservedEventIntake(capture, _store, clock),
            options, clock, NullLogger<GitHubSyncService>.Instance, contoso);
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
