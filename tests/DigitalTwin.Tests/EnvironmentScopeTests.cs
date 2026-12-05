using System.Net;
using System.Text;
using System.Text.Json;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Projections;
using DigitalTwin.Core.ReleaseAndDelivery;
using DigitalTwin.Core.RuntimeAndPlatform;
using DigitalTwin.Core.Systems;
using DigitalTwin.Tests.Infrastructure;
using Wolverine.Tracking;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>ADR-052: the tdd twin mirrors tdd, the uat twin uat, the prod twin prod.</summary>
public sealed class EnvironmentScopeTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-12-04T20:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    private static EnvironmentScope Scope(string? stage) => EnvironmentScope.For(stage, PlatformDefinition.Default);

    [Theory]
    [InlineData("uat", "uat", true)]
    [InlineData("uat", "UAT", true)]
    [InlineData("uat", "tdd", false)]
    [InlineData("uat", "prod", false)]
    [InlineData("prod", "uat", false)]
    [InlineData("tdd", "prod", false)]
    [InlineData("uat", null, true)]
    [InlineData("uat", "shared", true)]
    [InlineData("prod", "twin", true)]
    [InlineData("tdd", "pool-3", true)]
    [InlineData("uat", "pool-3", false)]
    [InlineData("prod", "pool", false)]
    public void AStageIsMirroredOnlyByItsOwnInstance(string scope, string? stage, bool kept)
        => Assert.Equal(kept, Scope(scope).IncludesStage(stage));

    [Theory]
    [InlineData("tdd", false)]
    [InlineData("uat", true)]
    [InlineData("prod", false)]
    public void AWebhookEventWhoseMessageNamesNoStageTakesItsStageFromTheEnvironmentId(string scope, bool kept)
    {
        // An interruption taken during a uat deployment: the message does not say " to uat", only the environment id does.
        const string body = """{"Payload":{"ServerUri":"https://clearmeasure.octopus.app","Event":{"Id":"Events-2051868","Category":"Modified","Message":"Took responsibility for interruption Sign-off","Occurred":"2026-12-05T05:27:10Z","RelatedDocumentIds":["Interruptions-8344","Deployments-61091","Environments-622","Projects-1121"]}}}""";
        var raw = RawIntakeEvent.ForWebhook(EventSourceKind.Octopus, IntakeKind.OctopusWebhook, body, [], At);

        var events = IntakeNormalizer.Normalize(raw, PlatformDefinition.Default);

        Assert.Equal("uat", Assert.Single(events).StageName);
        Assert.Equal(kept, Scope(scope).Apply([.. events]).Count == 1);
    }

    [Theory]
    [InlineData("tdd", "rg-cmdemo1-nonprod", true)]
    [InlineData("uat", "rg-cmdemo1-nonprod", true)]
    [InlineData("prod", "rg-cmdemo1-nonprod", false)]
    [InlineData("prod", "rg-cmdemo1-prod", true)]
    [InlineData("tdd", "rg-cmdemo1-prod", false)]
    public void SharedAzureInfrastructureFollowsTheResourceGroupThatHostsTheStage(string scope, string resourceGroup, bool kept)
        => Assert.Equal(kept, Scope(scope).IncludesItem("shared", resourceGroup));

    [Fact]
    public void UnscopedKeepsEverything()
    {
        var scope = Scope(null);
        Assert.False(scope.IsScoped);
        Assert.Same(EnvironmentScope.Platform, scope);
        var events = new[] { Deployment("prod"), Deployment("tdd"), PullRequest() };
        Assert.Equal(3, scope.Apply(events).Count);
    }

    [Fact]
    public void AnUnknownMirrorStageFailsAtStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Scope("staging"));
        Assert.Contains("staging", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeploymentsOfOtherStagesAreDroppedAndStagelessFactsKept()
    {
        var kept = Scope("uat").Apply([Deployment("tdd"), Deployment("uat"), Deployment("prod"), PullRequest()]);
        Assert.Equal("uat|", string.Join("|", kept.Select(e => e.StageName ?? "")));
    }

    [Fact]
    public void UpsertStateOfAnotherStageIsDropped()
    {
        var tdd = State(StateKinds.Delivery, "Deployments-1", new DeliveryExecutionSnapshot { DeploymentId = "Deployments-1", StageName = "tdd" });
        var uat = State(StateKinds.Delivery, "Deployments-2", new DeliveryExecutionSnapshot { DeploymentId = "Deployments-2", StageName = "uat" });
        var kept = Scope("uat").Apply([tdd, uat]);
        Assert.Equal("Deployments-2", Assert.Single(kept).SubjectId);
    }

    [Fact]
    public void ACompleteSetIsNarrowedToTheMirroredStage()
    {
        var set = State(StateKinds.Workload, "rg-cmdemo1-nonprod", new List<WorkloadRevisionSnapshot>
        {
            new() { Id = "tdd:ui", StageName = "tdd", DeployableName = "ui" },
            new() { Id = "uat:ui", StageName = "uat", DeployableName = "ui" }
        });
        var kept = Assert.Single(Scope("tdd").Apply([set]));
        var items = StateObservations.DeserializeSet(StateKinds.Workload, kept.PayloadJson).Cast<WorkloadRevisionSnapshot>().ToList();
        Assert.Equal("tdd:ui", Assert.Single(items).Id);
    }

    [Fact]
    public void PollerItemsAreFilteredBeforeTheyArePublished()
    {
        var resources = new[]
        {
            new AzureResourceSnapshot { ResourceId = "/a", Name = "ca-cmdemo1-tdd-ui", StageName = "tdd", ResourceGroup = "rg-cmdemo1-nonprod" },
            new AzureResourceSnapshot { ResourceId = "/b", Name = "ca-cmdemo1-prod-ui", StageName = "prod", ResourceGroup = "rg-cmdemo1-prod" },
            new AzureResourceSnapshot { ResourceId = "/c", Name = "acrcmdemo1", StageName = "shared", ResourceGroup = "rg-cmdemo1-nonprod" },
            new AzureResourceSnapshot { ResourceId = "/d", Name = "kv-prod-shared", StageName = "shared", ResourceGroup = "rg-cmdemo1-prod" }
        };
        Assert.Equal("/b,/d", string.Join(",", Scope("prod").Filter(resources).Select(r => r.ResourceId)));
        Assert.Equal("/a,/c", string.Join(",", Scope("tdd").Filter(resources).Select(r => r.ResourceId)));
        Assert.Equal(4, Scope(null).Filter(resources).Count());
    }

    private static ObservedEvent Deployment(string stage) => new()
    {
        EventId = $"dep-{stage}",
        IdempotencyKey = $"octopus:dep-{stage}",
        Source = EventSourceKind.Octopus,
        EventType = "dev.cdevents.environment.deployed",
        SubjectType = "deployment",
        SubjectId = $"Deployments-{stage}",
        StageName = stage,
        OccurredAt = At
    };

    private static ObservedEvent PullRequest() => new()
    {
        EventId = "pr-1",
        IdempotencyKey = "github:pr-1",
        Source = EventSourceKind.GitHub,
        EventType = "dev.cdevents.change.merged",
        SubjectType = "pull-request",
        SubjectId = "cmdemo1-workorders#1",
        OccurredAt = At
    };

    private static ObservedEvent State(StateKind kind, string subject, object payload)
        => StateObservations.ToEvent(kind, subject, payload, StateObservations.ContentHash(kind, payload), EventSourceKind.Octopus, At);
}

/// <summary>ADR-052 end to end: a scoped twin journals its own stage's Octopus deployments and drops the others'.</summary>
[Collection(SqlServerTests.Name)]
public sealed class EnvironmentScopeIntegrationTests(SqlServerFixture sql) : IAsyncLifetime, IDisposable
{
    private TwinAppFactory? _created;

    private TwinAppFactory Factory => _created ?? throw new InvalidOperationException("The factory is created in InitializeAsync.");

    public async Task InitializeAsync()
        => _created = new TwinAppFactory(await sql.CreateDatabaseAsync(), new Dictionary<string, string?> { ["Twin:MirrorStage"] = "uat" });

    public async Task DisposeAsync()
    {
        if (_created is not null)
        {
            await _created.DisposeAsync();
        }
    }

    public void Dispose() => _created?.Dispose();

    [Fact]
    public async Task TheUatTwinJournalsUatDeploymentsOnly()
    {
        using var client = Factory.CreateClient();
        using var health = JsonDocument.Parse(await client.GetStringAsync("/health"));
        Assert.Equal("uat", health.RootElement.GetProperty("mirrorStage").GetString());

        await PostOctopus(client, "Events-9101", "Deploy to uat succeeded for cmdemo1-ui release 2.4.9101 to uat");
        await PostOctopus(client, "Events-9102", "Deploy to prod succeeded for cmdemo1-ui release 2.4.9101 to prod");

        using var authed = Factory.CreateAuthedClient();
        var events = await authed.GetStringAsync("/api/events?source=Octopus&limit=50");
        Assert.Contains("octopus:Events-9101", events, StringComparison.Ordinal);
        Assert.DoesNotContain("octopus:Events-9102", events, StringComparison.Ordinal);
    }

    private async Task PostOctopus(HttpClient client, string id, string message)
    {
        var ev = JsonSerializer.Serialize(new { Id = id, Category = "DeploymentSucceeded", Message = message, Occurred = "2026-12-04T20:00:00Z", Username = "system", RelatedDocumentIds = Array.Empty<string>() });
        var payload = "{\"Timestamp\":\"2026-12-04T20:00:00Z\",\"EventType\":\"SubscriptionPayload\",\"Payload\":{\"ServerUri\":\"https://clearmeasure.octopus.app\",\"Event\":" + ev + "}}";
        HttpResponseMessage response = null!;
        await Factory.Services.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync((Func<Wolverine.IMessageContext, Task>)(async _ =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/hooks/octopus");
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                request.Headers.Add("X-Webhook-Secret", TwinAppFactory.WebhookSecret);
                response = await client.SendAsync(request);
            }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
