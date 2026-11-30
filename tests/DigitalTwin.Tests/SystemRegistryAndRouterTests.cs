using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Systems;
using Xunit;

namespace DigitalTwin.Tests;

public sealed class SystemRegistryTests
{
    [Fact]
    public void OneSystemBuildsAndIsThePrimary()
    {
        var registry = new SystemRegistry([PlatformDefinition.Cmdemo1()]);
        Assert.Equal("cmdemo1", registry.Primary.SystemSlug);
        Assert.Same(registry.Primary, registry.Find("CMDEMO1"));
        Assert.Null(registry.Find("nope"));
        Assert.Null(registry.Find(null));
    }

    [Fact]
    public void TwoSystemsWithSeparateScopesBuild()
    {
        var registry = SystemFixtures.TwoSystems();
        Assert.Equal(["cmdemo1", "contoso"], registry.Systems.Select(s => s.SystemSlug));
        Assert.Equal("contoso", registry.FindByRepository("contoso-retail", "contoso-api")!.SystemSlug);
        Assert.Equal("cmdemo1", registry.FindByOctopusSpace("https://clearmeasure.octopus.app/", "Spaces-355")!.SystemSlug);
        Assert.Equal("contoso", registry.FindByAzureScope("00000000-0000-0000-0000-000000000000", "RG-CONTOSO-PROD")!.SystemSlug);
        Assert.Equal("cmdemo1", registry.FindByProjectBoard("clearmeasure-aisf-sample-apps", 679)!.SystemSlug);
    }

    [Fact]
    public void AnEmptyRegistryStopsStartup()
        => Assert.Contains("at least one system", Assert.Throws<InvalidOperationException>(() => new SystemRegistry([])).Message, StringComparison.Ordinal);

    [Fact]
    public void ADuplicatedSystemIdStopsStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new SystemRegistry([PlatformDefinition.Cmdemo1(), PlatformDefinition.Cmdemo1()]));
        Assert.Contains("system id 'cmdemo1' is duplicated", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARepositoryClaimedByTwoSystemsStopsStartup()
    {
        var thief = SystemFixtures.Contoso(gitHubOrg: "clearmeasure-aisf-sample-apps", repositories: ["cmdemo1-workorders"]);
        var error = Assert.Throws<InvalidOperationException>(() => new SystemRegistry([PlatformDefinition.Cmdemo1(), thief]));
        Assert.Contains("GitHub repository 'clearmeasure-aisf-sample-apps/cmdemo1-workorders' is claimed by both 'cmdemo1' and 'contoso'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOctopusSpaceClaimedByTwoSystemsStopsStartup()
    {
        var thief = SystemFixtures.Contoso(octopusUrl: "https://clearmeasure.octopus.app", spaceId: "Spaces-355");
        var error = Assert.Throws<InvalidOperationException>(() => new SystemRegistry([PlatformDefinition.Cmdemo1(), thief]));
        Assert.Contains("Octopus instance and space 'https://clearmeasure.octopus.app/Spaces-355' is claimed by both", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAzureResourceGroupClaimedByTwoSystemsStopsStartup()
    {
        var cmdemo1 = PlatformDefinition.Cmdemo1();
        var thief = SystemFixtures.Contoso(subscriptionId: cmdemo1.Azure.SubscriptionId, prodResourceGroup: "rg-cmdemo1-prod");
        var error = Assert.Throws<InvalidOperationException>(() => new SystemRegistry([cmdemo1, thief]));
        Assert.Contains($"Azure subscription and resource group '{cmdemo1.Azure.SubscriptionId}/rg-cmdemo1-prod' is claimed by both", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ThePipelineIdsBothSystemsUseAreNotSingleOwner()
    {
        var registry = new SystemRegistry([PlatformDefinition.Cmdemo1(), SystemFixtures.Contoso(sharedPipelineId: "app-ui")]);
        Assert.Null(registry.FindBySinglePipelineOwner("app-ui"));
        Assert.Equal("cmdemo1", registry.FindBySinglePipelineOwner("app-dashboard")!.SystemSlug);
        Assert.True(registry.IsTwinPipeline("twin-observer"));
    }
}

public sealed class SystemRouterTests
{
    private readonly SystemRouter _router = new(SystemFixtures.TwoSystems());

    [Fact]
    public void AGitHubEventRoutesToItsSystemRepositoryAndPipelineByUrl()
    {
        var route = _router.Route(SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-workorders/pull/42"));
        Assert.Equal(FactRoute.ForSystem("cmdemo1", "clearmeasure-aisf-sample-apps/cmdemo1-workorders", "app-ui", "github.com/clearmeasure-aisf-sample-apps/cmdemo1-workorders"), route);
    }

    [Fact]
    public void AGitHubEventWithoutAUrlRoutesByThePayloadRepository()
    {
        var route = _router.Route(SystemFixtures.Event(EventSourceKind.GitHub, payload: """{"repository":{"full_name":"contoso-retail/contoso-api"}}"""));
        Assert.Equal(FactScope.System, route.Scope);
        Assert.Equal("contoso", route.SystemId);
        Assert.Equal("contoso-retail/contoso-api", route.RepositoryId);
        Assert.Equal("api", route.PipelineId);
    }

    [Theory]
    [InlineData("https://github.com/someone-else/stray-repo/commit/abc")]
    [InlineData("https://github.com/clearmeasure-aisf-sample-apps/not-in-any-system")]
    public void AGitHubEventFromARepositoryNoSystemClaimsIsUnrecognizedAndKept(string url)
    {
        var route = _router.Route(SystemFixtures.Event(EventSourceKind.GitHub, url: url));
        Assert.Equal(FactScope.Unrecognized, route.Scope);
        Assert.Null(route.SystemId);
        Assert.StartsWith("github.com/", route.Locator, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTwinsOwnRepositoryIsPlatformLevelNotPartOfASystem()
    {
        var route = _router.Route(SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-digitaltwin/actions/runs/1"));
        Assert.Equal(FactScope.Platform, route.Scope);
        Assert.Null(route.SystemId);
        Assert.Equal("clearmeasure-aisf-sample-apps/cmdemo1-digitaltwin", route.RepositoryId);
    }

    [Fact]
    public void AProjectBoardEventRoutesToTheSystemThatOwnsTheBoard()
    {
        var route = _router.Route(SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/orgs/clearmeasure-aisf-sample-apps/projects/679/views/1"));
        Assert.Equal("cmdemo1", route.SystemId);
        Assert.Equal(FactScope.Unrecognized, _router.Route(SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/orgs/clearmeasure-aisf-sample-apps/projects/1")).Scope);
    }

    [Fact]
    public void AnOctopusEventRoutesByInstanceAndSpace()
    {
        Assert.Equal("cmdemo1", _router.Route(SystemFixtures.Event(EventSourceKind.Octopus, url: "https://clearmeasure.octopus.app/app#/Spaces-355/tasks/ServerTasks-1", pipeline: "app-ui")).SystemId);
        Assert.Equal("contoso", _router.Route(SystemFixtures.Event(EventSourceKind.Octopus, url: "https://contoso.octopus.app/app#/Spaces-42")).SystemId);
        var stray = _router.Route(SystemFixtures.Event(EventSourceKind.Octopus, url: "https://clearmeasure.octopus.app/app#/Spaces-1/tasks/ServerTasks-9"));
        Assert.Equal(FactRoute.Unrecognized(null, "https://clearmeasure.octopus.app/Spaces-1"), stray);
    }

    [Fact]
    public void AnOctopusInstanceUnderASubPathRoutesByItsFullBaseUrl()
    {
        var hosted = SystemFixtures.Contoso(octopusUrl: "https://devops.contoso.example/octopus/", spaceId: "Spaces-7");
        var router = new SystemRouter(new SystemRegistry([PlatformDefinition.Cmdemo1(), hosted]));
        var route = router.Route(SystemFixtures.Event(EventSourceKind.Octopus, url: "https://devops.contoso.example/octopus/app#/Spaces-7/tasks/ServerTasks-3"));
        Assert.Equal("contoso", route.SystemId);
        Assert.Equal("https://devops.contoso.example/octopus/Spaces-7", route.Locator);
    }

    [Fact]
    public void TheTwinsOwnOctopusProjectIsPlatformLevel()
        => Assert.Equal(FactScope.Platform, _router.Route(SystemFixtures.Event(EventSourceKind.Octopus, url: "https://clearmeasure.octopus.app/app#/Spaces-355", pipeline: "twin-observer")).Scope);

    [Fact]
    public void AnAzureEventRoutesBySubscriptionAndResourceGroup()
    {
        var sub = PlatformDefinition.Cmdemo1().Azure.SubscriptionId;
        var payload = $$$"""{"data":{"resourceUri":"/subscriptions/{{{sub}}}/resourceGroups/rg-cmdemo1-prod/providers/Microsoft.App/containerApps/ca-cmdemo1-prod-ui"}}""";
        Assert.Equal("cmdemo1", _router.Route(SystemFixtures.Event(EventSourceKind.Azure, payload: payload, pipeline: "app-ui")).SystemId);

        var strayPayload = $$$"""{"data":{"resourceUri":"/subscriptions/{{{sub}}}/resourceGroups/rg-somebody-else/providers/x/y/z"}}""";
        var stray = _router.Route(SystemFixtures.Event(EventSourceKind.Azure, payload: strayPayload));
        Assert.Equal(FactScope.Unrecognized, stray.Scope);
        Assert.Equal($"{sub}/rg-somebody-else", stray.Locator);
    }

    [Fact]
    public void TheTwinsOwnAzureResourcesArePlatformLevel()
    {
        var sub = PlatformDefinition.Cmdemo1().Azure.SubscriptionId;
        var payload = $$$"""{"data":{"resourceUri":"/subscriptions/{{{sub}}}/resourceGroups/rg-cmdemo1-nonprod/providers/Microsoft.App/containerApps/ca-cmdemo1-twin"}}""";
        Assert.Equal(FactScope.Platform, _router.Route(SystemFixtures.Event(EventSourceKind.Azure, payload: payload, pipeline: "twin-observer")).Scope);
    }

    [Theory]
    [InlineData(EventSourceKind.Probe, "app-dashboard", FactScope.System, "cmdemo1")]
    [InlineData(EventSourceKind.Twin, "storefront", FactScope.System, "contoso")]
    [InlineData(EventSourceKind.Twin, "twin-observer", FactScope.Platform, null)]
    [InlineData(EventSourceKind.Probe, "unknown-pipeline", FactScope.Unrecognized, null)]
    [InlineData(EventSourceKind.Twin, null, FactScope.Platform, null)]
    public void FactsWithoutALocatorRouteByASingleOwnerPipeline(EventSourceKind source, string? pipeline, FactScope scope, string? systemId)
    {
        var route = _router.Route(SystemFixtures.Event(source, pipeline: pipeline));
        Assert.Equal(scope, route.Scope);
        Assert.Equal(systemId, route.SystemId);
    }

    [Fact]
    public void AnAmbiguousPipelineIsPlatformLevelRatherThanGuessed()
    {
        var router = new SystemRouter(new SystemRegistry([PlatformDefinition.Cmdemo1(), SystemFixtures.Contoso(sharedPipelineId: "app-ui")]));
        Assert.Equal(FactScope.Platform, router.Route(SystemFixtures.Event(EventSourceKind.Probe, pipeline: "app-ui")).Scope);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"repository":"full_name"}""")]
    [InlineData("[1,2]")]
    [InlineData("")]
    public void MalformedPayloadsNeverThrowAndStillRoute(string payload)
        => Assert.Equal(FactScope.Platform, _router.Route(SystemFixtures.Event(EventSourceKind.GitHub, payload: payload)).Scope);

    [Fact]
    public void ExistingCmdemo1HistoryRoutesToCmdemo1WithASingleSystem()
    {
        var router = new SystemRouter(new SystemRegistry([PlatformDefinition.Cmdemo1()]));
        Assert.Equal("cmdemo1", router.Route(SystemFixtures.Event(EventSourceKind.GitHub, url: "https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-system/pull/1")).SystemId);
        Assert.Equal("cmdemo1", router.Route(SystemFixtures.Event(EventSourceKind.Octopus, url: "https://clearmeasure.octopus.app/app#/Spaces-355/tasks/ServerTasks-1", pipeline: "app-ui")).SystemId);
        Assert.Equal("cmdemo1", router.Route(SystemFixtures.Event(EventSourceKind.Probe, pipeline: "app-ui")).SystemId);
    }
}

internal static class SystemFixtures
{
    public static SystemRegistry TwoSystems() => new([PlatformDefinition.Cmdemo1(), PlatformDefinitionTests.Contoso()]);

    /// <summary>The contoso example with the scopes a test wants to collide or share.</summary>
    public static PlatformDefinition Contoso(
        string? gitHubOrg = null,
        string[]? repositories = null,
        string? octopusUrl = null,
        string? spaceId = null,
        string? subscriptionId = null,
        string? prodResourceGroup = null,
        string? sharedPipelineId = null)
    {
        var c = PlatformDefinitionTests.Contoso();
        var pipelines = c.Pipelines.ToList();
        if (sharedPipelineId is not null)
        {
            pipelines.Add(new PipelineDefinition(sharedPipelineId, "Shared id", "BusinessApp", "contoso-api", null, null, false, false, "Same id as another system's pipeline."));
        }
        return new PlatformDefinition
        {
            PlatformName = c.PlatformName,
            SystemSlug = c.SystemSlug,
            SystemName = c.SystemName,
            TwinName = c.TwinName,
            GitHub = new GitHubPlatform
            {
                Org = gitHubOrg ?? c.GitHub.Org,
                SystemRepository = c.GitHub.SystemRepository,
                TwinRepository = c.GitHub.TwinRepository,
                ObservedRepositories = [.. c.GitHub.ObservedRepositories, .. repositories ?? []]
            },
            Octopus = new OctopusPlatform { Url = octopusUrl ?? c.Octopus.Url, SpaceId = spaceId ?? c.Octopus.SpaceId, SpaceSlug = c.Octopus.SpaceSlug },
            Azure = new AzurePlatform
            {
                SubscriptionId = subscriptionId ?? c.Azure.SubscriptionId,
                TenantId = c.Azure.TenantId,
                NonprodResourceGroup = c.Azure.NonprodResourceGroup,
                ProdResourceGroup = prodResourceGroup ?? c.Azure.ProdResourceGroup
            },
            DefaultPipelineId = c.DefaultPipelineId,
            Pipelines = pipelines,
            Stages = c.Stages,
            HostingBoundaries = c.HostingBoundaries,
            RepositoryPipelines = c.RepositoryPipelines,
            OctopusProjectPipelines = c.OctopusProjectPipelines
        };
    }

    private static int _sequence;

    public static ObservedEvent Event(EventSourceKind source, string? url = null, string? payload = null, string? pipeline = null, DateTimeOffset? at = null, string? stage = null)
    {
        var id = $"evt-{Interlocked.Increment(ref _sequence)}";
        return new ObservedEvent
        {
            EventId = id,
            IdempotencyKey = $"{source}:{id}".ToLowerInvariant(),
            Source = source,
            SourceEventId = id,
            EventType = "dev.cdevents.test",
            SubjectType = "test",
            SubjectId = id,
            Predicate = "tested",
            OccurredAt = at ?? TwinStateFixturesClock.Now,
            IngestedAt = at ?? TwinStateFixturesClock.Now,
            PipelineId = pipeline,
            StageName = stage,
            SourceUrl = url,
            Summary = $"{source} {id}",
            PayloadJson = payload ?? "{}"
        };
    }
}

internal static class TwinStateFixturesClock
{
    public static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-29T18:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
}
