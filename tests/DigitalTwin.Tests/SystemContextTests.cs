using System.Reflection;
using DigitalTwin.Application.Services;
using DigitalTwin.Azure;
using DigitalTwin.Core.ChangeChains;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Normalization;
using DigitalTwin.GitHub;
using DigitalTwin.Octopus;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#79 slice 2: every system-specific rule takes its system explicitly, so two systems coexist in one process.</summary>
public sealed class SystemContextTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheSameGitHubWebhookIsAttributedByTheSystemPassedInNotByAmbientState()
    {
        var contoso = PlatformDefinitionTests.Contoso();
        const string push = """{"ref":"refs/heads/main","after":"abc123","repository":{"name":"contoso-storefront","full_name":"contoso/contoso-storefront"},"head_commit":{"id":"abc123","message":"Fix cart","timestamp":"2026-11-29T11:00:00Z"}}""";

        var forContoso = GitHubEventNormalizer.NormalizeWebhook("push", "d-1", push, At, contoso);
        var forCmdemo1 = GitHubEventNormalizer.NormalizeWebhook("push", "d-2", push, At, PlatformDefinition.Cmdemo1());
        var forContosoAgain = GitHubEventNormalizer.NormalizeWebhook("push", "d-3", push, At, contoso);

        Assert.Equal("storefront", forContoso.PipelineId);
        Assert.NotEqual("storefront", forCmdemo1.PipelineId);
        Assert.Equal(forContoso.PipelineId, forContosoAgain.PipelineId);
    }

    [Fact]
    public void AnOctopusEventUsesTheGivenSystemsSpaceAndStages()
    {
        var contoso = PlatformDefinitionTests.Contoso();
        const string ev = """{"Id":"Events-9","Category":"DeploymentSucceeded","Message":"Deploy contoso-web release 1.0.1 to dev","Occurred":"2026-11-29T11:00:00Z"}""";

        var normalized = OctopusEventNormalizer.NormalizeSubscriptionPayload(ev, null, null, At, contoso);

        Assert.NotNull(normalized);
        Assert.Equal("storefront", normalized.PipelineId);
        Assert.Equal("dev", normalized.StageName);
        Assert.StartsWith($"{contoso.Octopus.Url}/app#/{contoso.Octopus.SpaceId}", normalized.SourceUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void DeliverySlotsFollowEachSystemsStages()
    {
        var contoso = PlatformDefinitionTests.Contoso();
        var cmdemo1 = PlatformDefinition.Cmdemo1();

        Assert.Equal([ChainStageKind.Tdd, ChainStageKind.Prod], DeliveryStageSlots.Kinds(contoso));
        Assert.Equal([ChainStageKind.Tdd, ChainStageKind.Uat, ChainStageKind.Prod], DeliveryStageSlots.Kinds(cmdemo1));
        Assert.Null(DeliveryStageSlots.MiddleStage(contoso));
        Assert.Equal("uat", DeliveryStageSlots.MiddleStage(cmdemo1));
        Assert.Equal(ChainStageKind.Prod, DeliveryStageSlots.KindOf(contoso, "prod"));
        Assert.Null(DeliveryStageSlots.KindOf(contoso, "uat"));
    }

    [Fact]
    public void ChangeChainsUseTheSystemCarriedByTheirSources()
    {
        var sources = new ChangeChainSources([], [], [], [], [], []) { Platform = PlatformDefinitionTests.Contoso() };

        Assert.Equal("contoso", sources.Platform.SystemSlug);
        Assert.Equal("cmdemo1", new ChangeChainSources([], [], [], [], [], []).Platform.SystemSlug);
    }

    [Fact]
    public void NoAssemblyHoldsAMutableProcessWidePlatform()
    {
        Assembly[] assemblies =
        [
            typeof(PlatformDefinition).Assembly, typeof(TwinQueryService).Assembly, typeof(GitHubSyncService).Assembly,
            typeof(OctopusSyncService).Assembly, typeof(AzureSyncService).Assembly, typeof(Program).Assembly
        ];
        const BindingFlags statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        var types = assemblies.SelectMany(a => a.GetTypes()).ToList();
        Assert.DoesNotContain(types, t => t.Name == "PlatformCatalog");

        var holders = types
            .SelectMany(t => t.GetFields(statics).Where(f => f.FieldType == typeof(PlatformDefinition) && !f.Name.Contains("k__BackingField", StringComparison.Ordinal))
                .Select(f => $"{t.FullName}.{f.Name}")
                .Concat(t.GetProperties(statics).Where(p => p.PropertyType == typeof(PlatformDefinition)).Select(p => $"{t.FullName}.{p.Name}")))
            .ToList();
        Assert.Equal(["DigitalTwin.Core.Hierarchy.PlatformDefinition.Default"], holders);
        Assert.Null(typeof(PlatformDefinition).GetProperty(nameof(PlatformDefinition.Default))!.SetMethod);
        Assert.Equal("cmdemo1", PlatformDefinition.Default.SystemSlug);
    }
}
