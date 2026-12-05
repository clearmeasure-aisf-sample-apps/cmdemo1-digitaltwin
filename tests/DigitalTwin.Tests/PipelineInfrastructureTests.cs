using System.Net;
using System.Text;
using Azure.Core;
using DigitalTwin.Application.Pipelines;
using DigitalTwin.Azure;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Systems;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#80 slice 3: Azure infrastructure per environment is part of the pipeline shape.</summary>
public sealed class PipelineInfrastructureTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 7, 0, 0, TimeSpan.Zero);
    private static readonly PlatformDefinition Cmdemo1 = PlatformDefinition.Cmdemo1();

    private const string Rows = """
        {"data":[
          {"name":"ca-cmdemo1-tdd-ui","type":"Microsoft.App/containerApps","resourceGroup":"rg-cmdemo1-nonprod"},
          {"name":"ca-cmdemo1-prod-ui","type":"Microsoft.App/containerApps","resourceGroup":"rg-cmdemo1-prod"},
          {"name":"log-shared-analytics","type":"Microsoft.OperationalInsights/workspaces","resourceGroup":"rg-cmdemo1-nonprod"},
          {"type":"Microsoft.Web/sites"}
        ]}
        """;

    [Fact]
    public void ResourcesAreGroupedByTheSystemsStageRulesAndUnmappedOnesAreCounted()
    {
        var fragment = AzureShapeParser.Parse(Rows, Cmdemo1);

        Assert.True(fragment.Complete);
        Assert.Equal(["microsoft.app/containerapps/ca-cmdemo1-tdd-ui"], Stage(fragment, "tdd"));
        Assert.Equal(["microsoft.app/containerapps/ca-cmdemo1-prod-ui"], Stage(fragment, "prod"));
        Assert.Equal(["microsoft.operationalinsights/workspaces/log-shared-analytics"], Stage(fragment, Cmdemo1.DefaultAzureStage));
        Assert.Contains(fragment.Notes, n => n.StartsWith("1 Azure resource(s) matched no stage rule", StringComparison.Ordinal));
    }

    [Fact]
    public void APagedResultIsIncomplete()
    {
        var fragment = AzureShapeParser.Parse("""{"data":[],"$skipToken":"next"}""", Cmdemo1);

        Assert.False(fragment.Complete);
        Assert.Contains(fragment.Notes, n => n.Contains("more resources than one page", StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutInfrastructureTheFingerprintIsUnchangedAndWithItItDiffers()
    {
        var before = PipelineShape.Create("cmdemo1", T0, [], [], ["tdd"]);
        var empty = PipelineShape.Create("cmdemo1", T0, [], [], ["tdd"], [new EnvironmentResources("tdd", [])]);
        var withInfra = PipelineShape.Create("cmdemo1", T0, [], [], ["tdd"], [new EnvironmentResources("tdd", ["b", "a", "A"])]);

        Assert.Equal(before.Fingerprint, empty.Fingerprint);
        Assert.Empty(empty.Infrastructure);
        Assert.NotEqual(before.Fingerprint, withInfra.Fingerprint);
        Assert.Equal(["a", "b"], Assert.Single(withInfra.Infrastructure).Resources);
    }

    [Fact]
    public void AnAddedAndARemovedResourceAreDifferencesButNotAgainstABaselineWithoutInfrastructure()
    {
        var baseline = Shape(new EnvironmentResources("prod", ["microsoft.sql/servers/sql-prod", "microsoft.app/containerapps/ui"]));
        var current = Shape(new EnvironmentResources("prod", ["microsoft.app/containerapps/ui", "microsoft.app/containerapps/api"]));

        var findings = PipelineShapeComparer.Compare(baseline, current);

        Assert.Contains(findings, f => f is { Kind: PipelineDriftKinds.ResourceRemoved, Severity: PipelineDriftSeverity.Medium } && f.Title == "Azure resource microsoft.sql/servers/sql-prod removed from Prod");
        Assert.Contains(findings, f => f is { Kind: PipelineDriftKinds.ResourceAdded, Severity: PipelineDriftSeverity.Info });
        Assert.Empty(PipelineShapeComparer.Compare(Shape(), current));
    }

    [Fact]
    public async Task AnIncompleteAzureReadKeepsTheInfrastructureFoundLastTime()
    {
        var clock = new ManualClock(T0);
        var azure = new PipelineShapeServiceTests.FakeSource("azure", () => AzureShapeParser.Parse(Rows, Cmdemo1));
        using var service = new PipelineShapeService([PipelineShapeServiceTests.GitHub(), PipelineShapeServiceTests.Octopus(), azure],
            new SystemRegistry([Cmdemo1]), new PipelineBaselineCatalog([]), clock, NullLogger<PipelineShapeService>.Instance);

        await service.DiscoverAsync(null, CancellationToken.None);
        var first = service.Get("cmdemo1")!.Current!;
        azure.Next = () => PipelineShapeFragment.Unavailable("azure", "Resource Graph query failed");
        clock.Now = T0.AddHours(6);
        await service.DiscoverAsync(null, CancellationToken.None);

        var view = service.Get("cmdemo1")!;
        Assert.Equal(3, first.Infrastructure.Count);
        Assert.Equal(first.Fingerprint, view.Current!.Fingerprint);
        Assert.Empty(view.History);
    }

    [Fact]
    public async Task TheSourceQueriesTheDeclaredGroupsWithItsCredential()
    {
        var arm = new StubArm(HttpStatusCode.OK);
        var source = Source(arm, Credentialed());

        var fragment = await source.DiscoverAsync(Cmdemo1, CancellationToken.None);

        Assert.Equal(3, fragment.Resources.Sum(r => r.Resources.Count));
        Assert.Contains("rg-cmdemo1-nonprod", arm.Body, StringComparison.Ordinal);
        Assert.Contains("rg-cmdemo1-prod", arm.Body, StringComparison.Ordinal);
        Assert.Equal("/providers/Microsoft.ResourceGraph/resources", arm.Path);
    }

    [Fact]
    public async Task TheSourceIsQuietWithoutCredentialsAndUnavailableWhenItCannotRead()
    {
        var unconfigured = await new AzurePipelineShapeSource(new HttpFactory(new StubArm(HttpStatusCode.OK)), Options.Create(new AzureOptions()))
            .DiscoverAsync(Cmdemo1, CancellationToken.None);
        var failed = await Source(new StubArm(HttpStatusCode.Forbidden), Credentialed()).DiscoverAsync(Cmdemo1, CancellationToken.None);
        var otherSubscription = await Source(new StubArm(HttpStatusCode.OK), new AzureOptions { SubscriptionId = "another" }).DiscoverAsync(Cmdemo1, CancellationToken.None);

        Assert.True(unconfigured.Complete);
        Assert.Empty(unconfigured.Resources);
        Assert.False(failed.Complete);
        Assert.False(otherSubscription.Complete);
        Assert.Contains("has no configured connector yet", otherSubscription.Notes.Single(), StringComparison.Ordinal);
    }

    private static List<string> Stage(PipelineShapeFragment fragment, string stage)
        => [.. fragment.Resources.Where(r => r.Environment == stage).SelectMany(r => r.Resources)];

    private static PipelineShape Shape(params EnvironmentResources[] infrastructure) => PipelineShape.Create("cmdemo1", T0, [], [], ["prod"], infrastructure);

    private static AzureOptions Credentialed() => new() { SubscriptionId = Cmdemo1.Azure.SubscriptionId };

    private static AzurePipelineShapeSource Source(StubArm arm, AzureOptions options)
        => new(new HttpFactory(arm), Options.Create(options), new StaticToken());

    private sealed class StaticToken : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("token", T0.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class StubArm(HttpStatusCode status) : HttpMessageHandler
    {
        public string Path { get; private set; } = "";
        public string Body { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Path = request.RequestUri!.AbsolutePath;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(Rows, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class HttpFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
