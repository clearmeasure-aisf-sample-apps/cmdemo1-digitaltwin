using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DigitalTwin.Api.Platform;
using DigitalTwin.Application.Connectors;
using DigitalTwin.Application.Services;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Systems;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#78 slice 2: connector instances from configuration, per-instance webhooks, and extra Octopus instances.</summary>
public sealed class ConnectorInstanceTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private static readonly ConnectorInstanceDefinition ContosoOctopus = new("octopus:contoso", ConnectorKind.Octopus, "contoso", "octopus-api-key-contoso", "webhook-secret-contoso");

    private static ConnectorInstanceCatalog Catalog(params ConnectorInstanceDefinition[] extras) => new(SystemFixtures.TwoSystems(), extras);

    [Fact]
    public void WithoutConfigurationTheTwinRunsItsFourDefaultInstances()
    {
        var catalog = new ConnectorInstanceCatalog(new SystemRegistry([PlatformDefinition.Cmdemo1()]), []);

        Assert.Equal(["github:cmdemo1", "octopus:cmdemo1", "azure:cmdemo1", "probes:cmdemo1"], catalog.Instances.Select(i => i.Id));
        Assert.All(catalog.Instances, i => Assert.True(i.IsDefault));
        Assert.Empty(catalog.Extras);
    }

    [Fact]
    public void AnExtraOctopusInstanceBelongsToItsOwnSystem()
    {
        var catalog = Catalog(ContosoOctopus);

        var found = catalog.Find("OCTOPUS:CONTOSO");
        Assert.NotNull(found);
        Assert.Equal("contoso", found.SystemId);
        Assert.False(found.IsDefault);
        Assert.Equal([ContosoOctopus.Id], catalog.Extras.Select(e => e.Id));
    }

    [Theory]
    [InlineData("octopus:cmdemo1", "Octopus", "contoso", "unique")]
    [InlineData("octopus:nowhere", "Octopus", "nowhere", "not a mirrored system")]
    [InlineData("github:contoso", "GitHub", "contoso", "cannot run as extra instances yet")]
    [InlineData("Octopus Contoso", "Octopus", "contoso", "ids are lower-case")]
    public void AnInvalidExtraStopsStartup(string id, string kind, string system, string reason)
    {
        var extra = new ConnectorInstanceDefinition(id, Enum.Parse<ConnectorKind>(kind), system, "key", "hook");
        var error = Assert.Throws<InvalidOperationException>(() => Catalog(extra));
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnExtraNeedsBothSecretNames()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Catalog(ContosoOctopus with { CredentialSecret = null, WebhookSecret = " " }));
        Assert.Contains("credentialSecret", error.Message, StringComparison.Ordinal);
        Assert.Contains("webhookSecret", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InstancesAndSecretsComeFromConfiguration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Twin:Connectors:Instances"] = """[{"id":"octopus:contoso","kind":"Octopus","system":"contoso","credentialSecret":"octopus-api-key-contoso","webhookSecret":"webhook-secret-contoso"}]""",
            ["Twin:ConnectorSecrets:webhook-secret-contoso"] = "s3cret"
        }).Build();

        var catalog = ConnectorInstancesConfiguration.Load(config, SystemFixtures.TwoSystems());

        Assert.Equal(ContosoOctopus, catalog.Find("octopus:contoso"));
        Assert.Equal("s3cret", ConnectorInstancesConfiguration.Secret(config, "webhook-secret-contoso"));
        Assert.Null(ConnectorInstancesConfiguration.Secret(config, "octopus-api-key-contoso"));
        Assert.Throws<InvalidOperationException>(() => ConnectorInstancesConfiguration.Parse("{not json"));
    }

    [Fact]
    public void AnExtraInstancesFactKeysAreScopedAndDefaultKeysAreUnchanged()
    {
        var facts = new List<ObservedEvent> { new() { IdempotencyKey = "octopus:Events-1" } };

        Assert.Equal("octopus:Events-1", ConnectorFactScope.Apply(facts, null)[0].IdempotencyKey);
        ConnectorFactScope.Apply(facts, "octopus:contoso");
        ConnectorFactScope.Apply(facts, "octopus:contoso");
        Assert.Equal("octopus:contoso|octopus:Events-1", facts[0].IdempotencyKey);
    }

    [Fact]
    public void AWebhookOnAnExtraInstanceIsNormalizedWithItsSystemAndScopedKeys()
    {
        var registry = SystemFixtures.TwoSystems();
        var resolver = new IntakeSystemResolver(registry, Catalog(ContosoOctopus));
        const string body = """{"Payload":{"ServerUri":"https://contoso.octopus.app","Event":{"Id":"Events-9","Category":"DeploymentSucceeded","Message":"Deploy contoso-web release 1.0.1 to dev","Occurred":"2026-11-29T11:00:00Z"}}}""";

        var viaInstance = RawIntakeEvent.ForWebhook(EventSourceKind.Octopus, IntakeKind.OctopusWebhook, body,
            [new(IntakeSystemResolver.ConnectorHeader, "octopus:contoso")], At);
        var viaLegacy = RawIntakeEvent.ForWebhook(EventSourceKind.Octopus, IntakeKind.OctopusWebhook, body, [], At);

        Assert.Equal("contoso", resolver.For(viaInstance).SystemSlug);
        Assert.Equal("cmdemo1", resolver.For(viaLegacy).SystemSlug);
        Assert.Equal("octopus:contoso|octopus:Events-9", viaInstance.DedupeKey);
        Assert.Equal("octopus:Events-9", viaLegacy.DedupeKey);

        var fact = Assert.Single(IntakeNormalizer.Normalize(viaInstance, resolver.For(viaInstance)));
        Assert.Equal("storefront", fact.PipelineId);
        Assert.Equal("octopus:contoso|octopus:Events-9", fact.IdempotencyKey);
        Assert.Equal("octopus:Events-9", Assert.Single(IntakeNormalizer.Normalize(viaLegacy, resolver.For(viaLegacy))).IdempotencyKey);
    }

    [Fact]
    public void AReplayAfterTheInstanceWasRemovedStillUsesTheSystemRecordedAtReceipt()
    {
        var resolver = new IntakeSystemResolver(SystemFixtures.TwoSystems(), Catalog());
        var raw = RawIntakeEvent.ForWebhook(EventSourceKind.Octopus, IntakeKind.OctopusWebhook, "{}",
            [new(IntakeSystemResolver.ConnectorHeader, "octopus:contoso"), new(IntakeSystemResolver.SystemHeader, "contoso")], At);
        Assert.Equal("contoso", resolver.For(raw).SystemSlug);
    }

    [Fact]
    public void AnUnknownConnectorHeaderFallsBackToThePrimarySystem()
    {
        var resolver = new IntakeSystemResolver(SystemFixtures.TwoSystems(), Catalog());
        var raw = RawIntakeEvent.ForWebhook(EventSourceKind.Octopus, IntakeKind.OctopusWebhook, "{}", [new(IntakeSystemResolver.ConnectorHeader, "octopus:gone")], At);
        Assert.Equal("cmdemo1", resolver.For(raw).SystemSlug);
    }

    [Fact]
    public void AWebhookRejectionIsRecordedAgainstItsConnector()
    {
        var host = new ConnectorHost([new FakeConnector("octopus:contoso", ConnectorKind.Octopus), new FakeConnector("octopus:cmdemo1", ConnectorKind.Octopus)],
            new ManualClock(At), NullLogger<ConnectorHost>.Instance);

        host.RecordWebhookRejection("octopus:contoso", "webhook signature or secret does not match this connector");
        host.RecordWebhookRejection("not-a-connector", "ignored");

        var health = host.GetHealth().ToDictionary(h => h.InstanceId);
        Assert.Equal(1, health["octopus:contoso"].WebhookRejections);
        Assert.Equal(At, health["octopus:contoso"].LastWebhookRejectionAt);
        Assert.Contains("does not match", health["octopus:contoso"].LastWebhookRejection, StringComparison.Ordinal);
        Assert.Equal(0, health["octopus:cmdemo1"].WebhookRejections);
    }

    [Fact]
    public async Task AnExtraOctopusConnectorUsesItsIdAndLeavesDriftToThePrimary()
    {
        var sync = new CountingOctopus();
        var drift = new FakeDrift();
        var connector = new OctopusConnector(sync, drift, Options.Create(new PollingOptions()), PlatformDefinitionTests.Contoso(), ContosoOctopus);

        await connector.PollAsync("poll", default);

        Assert.Equal(new ConnectorDescriptor("octopus:contoso", ConnectorKind.Octopus, "contoso", "https://contoso.octopus.app/" + PlatformDefinitionTests.Contoso().Octopus.SpaceId), connector.Descriptor);
        Assert.Equal(1, sync.Syncs);
        Assert.Equal(0, drift.Evaluations);
    }

    private sealed class CountingOctopus : IOctopusSyncService
    {
        public int Syncs { get; private set; }
        public Task SyncAsync(bool fullBackfill, CancellationToken ct) { Syncs++; return Task.CompletedTask; }
        public Task<WebhookRegistrationStatus> EnsureSubscriptionRegisteredAsync(string twinPublicBaseUrl, CancellationToken ct) => Task.FromResult(new WebhookRegistrationStatus());
    }
}

/// <summary>Webhooks are verified per connector instance, end to end.</summary>
[Collection(SqlServerTests.Name)]
public sealed class ConnectorInstanceApiTests(SqlServerFixture sql)
{
    private const string ContosoSecret = "contoso-hook-secret-789";

    [Fact]
    public async Task AWebhookSignedWithAnotherConnectorsSecretIsRejectedAndRecordedAgainstTheTarget()
    {
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?>
        {
            ["Twin:Systems:Json"] = SystemsConfigurationTests.SystemsJson(),
            ["Twin:Connectors:Instances"] = """[{"id":"octopus:contoso","kind":"Octopus","system":"contoso","credentialSecret":"octopus-api-key-contoso","webhookSecret":"webhook-secret-contoso"}]""",
            ["Twin:ConnectorSecrets:webhook-secret-contoso"] = ContosoSecret
        });
        using var client = app.CreateAuthedClient();
        const string body = """{"Payload":{"Event":{"Id":"Events-77","Category":"DeploymentSucceeded","Message":"Deploy contoso-web release 1.0.2 to dev"}}}""";

        // Signed with the twin's own (cmdemo1) secret, so not with this connector's.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Hook("/hooks/octopus:contoso", body, TwinAppFactory.WebhookSecret))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Hook("/hooks/octopus:contoso", body, ContosoSecret))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Hook("/hooks/octopus:nowhere", body, ContosoSecret))).StatusCode);

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var connectors = await client.GetFromJsonAsync<JsonElement>("/api/connectors", json);
        var contoso = connectors.EnumerateArray().Single(c => c.GetProperty("instanceId").GetString() == "octopus:contoso");
        Assert.Equal("contoso", contoso.GetProperty("systemId").GetString());
        Assert.Equal(1, contoso.GetProperty("webhookRejections").GetInt64());
        Assert.Contains(connectors.EnumerateArray(), c => c.GetProperty("instanceId").GetString() == "octopus:cmdemo1");
    }

    private static HttpRequestMessage Hook(string path, string body, string secret)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Webhook-Secret", secret);
        return request;
    }
}
