using System.Net;
using System.Text;
using System.Text.Json;
using Azure.Core;
using DigitalTwin.Api.Platform;
using DigitalTwin.Application.Connectors;
using DigitalTwin.Application.Services;
using DigitalTwin.Azure;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Projections;
using DigitalTwin.Persistence;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#78 slice 4: an extra Azure connector instance polls its own system's resource changes with scoped keys.</summary>
public sealed class AzureExtraInstanceTests : IAsyncLifetime, IAsyncDisposable
{
    private static readonly DateTimeOffset At = new(2026, 12, 5, 7, 0, 0, TimeSpan.Zero);
    private static readonly ConnectorInstanceDefinition ContosoAzure = new("azure:contoso", ConnectorKind.Azure, "contoso", "azure-sp-contoso");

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
    public void AnAzureExtraNeedsACredentialButNoWebhookSecret()
    {
        var catalog = new ConnectorInstanceCatalog(SystemFixtures.TwoSystems(), [ContosoAzure]);

        Assert.Equal([ContosoAzure.Id], catalog.Extras.Select(e => e.Id));
        var error = Assert.Throws<InvalidOperationException>(() => new ConnectorInstanceCatalog(SystemFixtures.TwoSystems(), [ContosoAzure with { CredentialSecret = null }]));
        Assert.Contains("credentialSecret", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("webhookSecret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExtraAzureInstanceJournalsOnlyScopedResourceChanges()
    {
        var arm = new StubArm();
        var capture = new CapturingPublisher();

        await Sync(arm, capture, Credentialed()).SyncAsync(false, CancellationToken.None);

        var facts = capture.All();
        Assert.Single(facts);
        Assert.StartsWith("azure:contoso|", facts[0].IdempotencyKey, StringComparison.Ordinal);
        Assert.DoesNotContain(facts, StateObservations.IsStateEvent);
        Assert.Equal(["providers/Microsoft.ResourceGraph/resources"], arm.Paths);
        Assert.Contains("rg-contoso", arm.LastQuery, StringComparison.Ordinal);
        Assert.Equal("ok", (await _store.GetCursorsAsync(CancellationToken.None)).Single(c => c.SourceKey == "azure:contoso").Status);
    }

    [Fact]
    public async Task AnExtraAzureInstanceWithoutItsCredentialFailsWithTheReason()
    {
        var sync = Sync(new StubArm(), new CapturingPublisher(), new AzureOptions());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncAsync(false, CancellationToken.None));

        Assert.Equal("azure:contoso: its credential secret is not configured.", error.Message);
        Assert.Equal("error", (await _store.GetCursorsAsync(CancellationToken.None)).Single(c => c.SourceKey == "azure:contoso").Status);
    }

    [Fact]
    public async Task AnExtraAzureConnectorUsesItsIdAndLeavesDriftToThePrimary()
    {
        var sync = new CountingAzure();
        var drift = new FakeDrift();
        var connector = new AzureConnector(sync, drift, Options.Create(new PollingOptions()), PlatformDefinitionTests.Contoso(), ContosoAzure);

        await connector.PollAsync("poll", CancellationToken.None);

        Assert.Equal("azure:contoso", connector.Descriptor.InstanceId);
        Assert.Equal((1, 0), (sync.Syncs, drift.Evaluations));
    }

    [Theory]
    [InlineData("""{"tenantId":"t","clientId":"c","clientSecret":"s"}""", true)]
    [InlineData("""{"tenantId":"t","clientId":"c"}""", false)]
    [InlineData("not json", false)]
    [InlineData(null, false)]
    public void TheCredentialSecretIsReadAsOneJsonValue(string? secret, bool complete)
    {
        var options = AzureCredentialSecret.ToOptions(secret, "sub-1");

        Assert.Equal("sub-1", options.SubscriptionId);
        Assert.Equal(complete, options is { TenantId.Length: > 0, ClientId.Length: > 0, ClientSecret.Length: > 0 });
    }

    private static AzureOptions Credentialed() => new() { TenantId = "t", ClientId = "c", ClientSecret = "s" };

    private AzureSyncService Sync(StubArm arm, CapturingPublisher capture, AzureOptions options)
    {
        var clock = new ManualClock(At);
        return new AzureSyncService(new HttpFactory(arm), _store, new StateObservationPublisher(capture, _store, clock),
            new ObservedEventIntake(capture, _store, clock), Options.Create(options), clock, NullLogger<AzureSyncService>.Instance,
            PlatformDefinitionTests.Contoso(), new AzureInstanceScope("azure:contoso"), new StaticToken());
    }

    private sealed class StaticToken : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("token", At.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class StubArm : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public string LastQuery { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath.TrimStart('/'));
            LastQuery = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            const string body = """
                {"data":[{"id":"chg-1","targetResourceId":"/subscriptions/sub/resourceGroups/rg-contoso/providers/Microsoft.Web/sites/contoso-web",
                "targetResourceType":"Microsoft.Web/sites","changeType":"Update","timestamp":"2026-12-05T06:30:00Z","changedBy":"someone@contoso.com"}]}
                """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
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

    private sealed class CountingAzure : IAzureSyncService
    {
        public int Syncs { get; private set; }
        public Task SyncAsync(bool fullBackfill, CancellationToken ct) { Syncs++; return Task.CompletedTask; }
        public Task<WebhookRegistrationStatus> TryEnsureEventGridSubscriptionsAsync(string twinPublicBaseUrl, CancellationToken ct) => Task.FromResult(new WebhookRegistrationStatus());
    }
}
