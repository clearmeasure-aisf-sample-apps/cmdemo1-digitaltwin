using System.Text.Json;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Normalization;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Systems;
using DigitalTwin.Core.Translation;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#75 slice 3a (ADR-050): step 1 resolves Azure resources from platform rules instead of guessing from names; ChangeDelivered.</summary>
public sealed class Slice3ATranslationTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-29T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly SystemRouter Router = new(new SystemRegistry([PlatformDefinition.Cmdemo1()]));
    private static readonly string[] Deployment5 = ["Deployments-5"];
    private static readonly string[] Deployment9 = ["Deployments-9"];

    // ---------------- Resolver ----------------

    [Theory]
    [InlineData("ca-cmdemo1-uat-ui-fccv", "rg-cmdemo1-nonprod", "app-ui", "ui", "uat")]
    [InlineData("ca-cmdemo1-tdd-ui", "rg-cmdemo1-nonprod", "app-ui", "ui", "tdd")]
    [InlineData("swa-cmdemo1-prod-dashboard", "rg-cmdemo1-prod", "app-dashboard", "dashboard", "prod")]
    [InlineData("sqldb-cmdemo1-twin-tdd", "rg-cmdemo1-nonprod", "twin-observer", null, "twin")]
    [InlineData("kvcmdemo1twinykxnp", "rg-cmdemo1-nonprod", "twin-observer", null, "twin")]
    [InlineData("id-cmdemo1-prod-scorecard-site", "rg-cmdemo1-prod", "measurement-scorecard", "scorecard", "prod")]
    [InlineData("sql-cmdemo1-prod-swxdz", "rg-cmdemo1-prod", "system-gitops", null, "prod")]
    [InlineData("acrcmdemo1chu4gq", "rg-cmdemo1-nonprod", "system-gitops", null, "shared")]
    public void Cmdemo1ResourcesResolveFromItsRules(string name, string resourceGroup, string pipeline, string? deployable, string stage)
        => Assert.Equal(new AzureResourceOwner(pipeline, deployable, stage), PlatformDefinition.Cmdemo1().ResolveAzureResource(name, resourceGroup));

    [Theory]
    [InlineData("guid-store-tdd")]
    [InlineData("build-cache-tdd")]
    [InlineData("stbuildartifacts")]
    public void NamesThatOnlyContainTheLettersUiAreNotTheWorkOrdersUi(string name)
    {
        var owner = PlatformDefinition.Cmdemo1().ResolveAzureResource(name, "rg-cmdemo1-nonprod");
        Assert.Equal("system-gitops", owner.PipelineId);
        Assert.Null(owner.Deployable);
    }

    [Fact]
    public void TheFirstMatchingRuleWinsAndAResourceGroupRuleMatchesAnyName()
    {
        var json = File.ReadAllText(PlatformDefinitionTests.ContosoPath()).Replace(
            "{ \"pipelineId\": \"api\", \"nameTokens\": [\"api\"], \"nameContains\": [], \"resourceGroups\": [] }",
            "{ \"pipelineId\": \"api\", \"nameTokens\": [\"api\"], \"nameContains\": [], \"resourceGroups\": [\"rg-contoso-orders\"] }",
            StringComparison.Ordinal);
        var contoso = PlatformDefinition.FromJson(json);
        Assert.Equal("storefront", contoso.ResolveAzureResource("ca-contoso-web-api-dev", "rg-contoso-dev").PipelineId);
        Assert.Equal(("api", "api"), (contoso.ResolveAzureResource("kv-anything", "rg-contoso-orders").PipelineId, contoso.ResolveAzureResource("kv-anything", "rg-contoso-orders").Deployable));
        Assert.Equal(new AzureResourceOwner("system", null, null), contoso.ResolveAzureResource(null, null));
    }

    [Fact]
    public void ARuleForAnUnknownPipelineFailsAtStartup()
    {
        var json = File.ReadAllText(PlatformDefinitionTests.ContosoPath()).Replace("\"pipelineId\": \"api\"", "\"pipelineId\": \"orders\"", StringComparison.Ordinal);
        var error = Assert.Throws<InvalidOperationException>(() => PlatformDefinition.FromJson(json));
        Assert.Contains("azureResourceRules maps to unknown pipeline 'orders'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTwinsOwnResourcesAreKnownFromTheRulesNotFromTheLettersTwin()
    {
        var cmdemo1 = PlatformDefinition.Cmdemo1();
        Assert.True(cmdemo1.IsTwinResource("ca-cmdemo1-twin-uat", "rg-cmdemo1-nonprod"));
        Assert.True(cmdemo1.IsTwinResource("stcmdemo1twinykxnp", "rg-cmdemo1-nonprod"));
        Assert.False(cmdemo1.IsTwinResource("ca-twinkle-app", "rg-cmdemo1-nonprod"));
        Assert.False(cmdemo1.IsTwinResource("ca-cmdemo1-tdd-ui", "rg-cmdemo1-nonprod"));
    }

    // ---------------- Normalizers ----------------

    [Fact]
    public void EventGridAndResourceGraphFactsCarryTheResolvedOwner()
    {
        var write = TranslationFixtures.AzureWrite("ca-cmdemo1-uat-ui-fccv", "rg-cmdemo1-nonprod", "deployer", T0);
        Assert.Equal(("app-ui", "ui", "uat"), (write.PipelineId, write.DeployableName, write.StageName));

        var guid = TranslationFixtures.AzureWrite("guid-store-tdd", "rg-cmdemo1-nonprod", "deployer", T0);
        Assert.Equal(("system-gitops", (string?)null, "tdd"), (guid.PipelineId, guid.DeployableName, guid.StageName));

        var change = AzureEventNormalizer.NormalizeResourceChange("c1",
            "/subscriptions/s/resourceGroups/rg-cmdemo1-prod/providers/Microsoft.Web/staticSites/swa-cmdemo1-prod-dashboard",
            "Microsoft.Web/staticSites", "Update", "write", "deployer", T0, T0, "{}");
        Assert.Equal(("app-dashboard", "dashboard", "prod"), (change.PipelineId, change.DeployableName, change.StageName));
    }

    [Fact]
    public void AnOctopusMessageNamesAProjectOnlyAsAWholeToken()
    {
        var contoso = PlatformDefinition.FromJson(File.ReadAllText(PlatformDefinitionTests.ContosoPath())
            .Replace("\"contoso-web\": \"storefront\",", "\"contoso-web\": \"storefront\",\n    \"contoso-web-beta\": \"api\",", StringComparison.Ordinal));
        Assert.Equal("contoso-web-beta", contoso.FindOctopusProjectInText("Deploy to dev succeeded for contoso-web-beta release 1.2.3 to dev"));
        Assert.Equal("contoso-web", contoso.FindOctopusProjectInText("Deploy to dev succeeded for contoso-web release 1.2.3 to dev"));
        Assert.Null(contoso.FindOctopusProjectInText("Deploy to dev succeeded for xcontoso-web release 1.2.3"));

        var json = JsonSerializer.Serialize(new { Id = "Events-1", Category = "DeploymentSucceeded", Message = "Deploy to dev succeeded for contoso-web-beta release 1.2.3 to dev", Occurred = "2026-11-29T10:00:00Z", Username = "system", RelatedDocumentIds = Deployment5 });
        using var doc = JsonDocument.Parse(json);
        var fact = OctopusEventNormalizer.NormalizeAuditEventElement(doc.RootElement, "https://contoso.octopus.app", null, null, IngestionChannel.Webhook, T0, system: contoso);
        Assert.Equal("api", fact.PipelineId);
    }

    // ---------------- Translator re-resolves Azure facts ----------------

    [Fact]
    public void AStoredGuessIsReResolvedFromTheFactsKeys()
    {
        // A row journaled by the old step 1, which called "build-cache-tdd" the Work Orders UI.
        var stale = TranslationFixtures.AzureWrite("build-cache-tdd", "rg-cmdemo1-nonprod", "someone@contoso.com", T0);
        stale.PipelineId = "app-ui";
        stale.DeployableName = "ui";
        var result = TranslationFixtures.Translate(stale);
        var change = Assert.Single(result.Events, e => e.Type == DomainEventTypes.UnrecognizedInfrastructureChange);
        Assert.Equal("system-gitops", change.PipelineId);
        Assert.Equal("System GitOps & Infra", change.Deployable);
        Assert.Equal("tdd", change.Stage);
    }

    [Fact]
    public void ATwinResourceWithACompactNameIsTheTwinsOwnEvenWhenTheRowSaysOtherwise()
    {
        var write = TranslationFixtures.AzureWrite("kvcmdemo1twinykxnp", "rg-cmdemo1-nonprod", "deployer", T0);
        write.PipelineId = "system-gitops";
        var result = TranslationFixtures.Translate(write);
        Assert.Empty(result.Events);
        Assert.Equal(TranslationRules.PlatformOwnRuleId, Assert.Single(result.Dispositions).RuleId);
    }

    // ---------------- ChangeDelivered ----------------

    private static ObservedEvent Deploy(string environment, DateTimeOffset at, string version = "1.0.180", string id = "Deployments-71")
        => TranslationFixtures.Octopus("DeploymentSucceeded", $"Deploy to {environment} succeeded for cmdemo1-ui release {version} to {environment}", id, environment, at);

    private static ObservedEvent Revision(DateTimeOffset at, string stage = "prod")
        => TranslationFixtures.Fact(EventSourceKind.Azure, "twin.azure.revision.changed", $"ca-cmdemo1-{stage}-ui--abc", at, stage: stage, subjectType: "containerAppRevision");

    private static readonly ReleaseProvenance UiProvenance = new("cmdemo1", "app-ui", "1.0.180", "MERGE123");

    private static TranslationResult Translate(DateTimeOffset asOf, IEnumerable<ReleaseProvenance> provenance, params ObservedEvent[] facts)
        => DomainTranslator.Translate(facts.Select(f => new TranslationInput(f,
            f.Source == EventSourceKind.Azure ? FactRoute.ForSystem("cmdemo1", null, null, "cmdemo1") : Router.Route(f),
            ObservedFactKeys.Extract(f))), Router.Registry, asOf: asOf, provenance: provenance);

    [Fact]
    public void AProductionRolloutWithProvenanceIsAChangeDelivered()
    {
        var merged = TranslationFixtures.PullRequest("closed", 2194, merged: true, T0.AddHours(-2));
        var result = Translate(T0.AddMinutes(20), [UiProvenance], merged, Deploy("Prod", T0), Revision(T0.AddMinutes(1)));

        var delivered = Assert.Single(result.Events, e => e.Type == DomainEventTypes.ChangeDelivered);
        Assert.Equal("Work Orders UI 1.0.180 (merge12), change #2194, delivered to Prod", delivered.Title);
        Assert.Equal(("1.0.180", "merge123", 2194), (delivered.Version, delivered.Commit, delivered.PullRequest));
        Assert.Equal(("prod", RolloutConfidence.Confirmed), (delivered.Stage, delivered.Confidence));
        Assert.Equal(T0 + DomainTranslator.HealthWindow, delivered.OccurredAt);
        Assert.Contains(merged.IdempotencyKey, delivered.EvidenceKeys);
        Assert.Equal(TranslationRules.ChangeDelivered, delivered.RuleId);
    }

    [Fact]
    public void ARolloutBeforeProductionIsNotADelivery()
        => Assert.DoesNotContain(Translate(T0.AddMinutes(20), [UiProvenance], Deploy("UAT", T0), Revision(T0.AddMinutes(1), "uat")).Events,
            e => e.Type == DomainEventTypes.ChangeDelivered);

    [Fact]
    public void WithoutProvenanceTheRolloutStandsAndNoDeliveryIsNamed()
    {
        var result = Translate(T0.AddMinutes(20), [], Deploy("Prod", T0));
        Assert.Single(result.Events, e => e.Type == DomainEventTypes.RolledOut);
        Assert.DoesNotContain(result.Events, e => e.Type == DomainEventTypes.ChangeDelivered);
    }

    [Theory]
    [InlineData("contoso", "app-ui", "1.0.180")]
    [InlineData("cmdemo1", "app-dashboard", "1.0.180")]
    [InlineData("cmdemo1", "app-ui", "1.0.181")]
    public void ProvenanceForAnotherSystemPipelineOrVersionDoesNotDeliver(string system, string pipeline, string version)
        => Assert.DoesNotContain(Translate(T0.AddMinutes(20), [new ReleaseProvenance(system, pipeline, version, "abc")], Deploy("Prod", T0)).Events,
            e => e.Type == DomainEventTypes.ChangeDelivered);

    [Fact]
    public void ADeliveryWithoutAMatchingMergeHasNoPullRequest()
    {
        var delivered = Assert.Single(Translate(T0.AddMinutes(20), [UiProvenance with { Commit = "fffffff0" }], Deploy("Prod", T0)).Events,
            e => e.Type == DomainEventTypes.ChangeDelivered);
        Assert.Null(delivered.PullRequest);
        Assert.Equal(RolloutConfidence.Partial, delivered.Confidence);
        Assert.Equal("Work Orders UI 1.0.180 (fffffff) delivered to Prod", delivered.Title);
    }

    [Fact]
    public void TheDeliveryIdIsStableAcrossInputOrderAndRedelivery()
    {
        var deploy = Deploy("Prod", T0);
        var merged = TranslationFixtures.PullRequest("closed", 2194, merged: true, T0.AddHours(-2));
        var a = Assert.Single(Translate(T0.AddMinutes(20), [UiProvenance], merged, deploy).Events, e => e.Type == DomainEventTypes.ChangeDelivered);
        var b = Assert.Single(Translate(T0.AddMinutes(30), [UiProvenance, UiProvenance], deploy, merged, deploy).Events, e => e.Type == DomainEventTypes.ChangeDelivered);
        Assert.Equal(a.Id, b.Id);
    }

    [Fact]
    public void ATwoStageSystemDeliversFromItsOwnProductionStage()
    {
        var contoso = PlatformDefinitionTests.Contoso();
        var router = new SystemRouter(new SystemRegistry([contoso]));
        var json = JsonSerializer.Serialize(new { Id = "Events-9", Category = "DeploymentSucceeded", Message = "Deploy to prod succeeded for contoso-web release 2.0.1 to prod", Occurred = "2026-11-29T10:00:00Z", Username = "system", RelatedDocumentIds = Deployment9 });
        using var doc = JsonDocument.Parse(json);
        var fact = OctopusEventNormalizer.NormalizeAuditEventElement(doc.RootElement, "https://contoso.octopus.app", null, null, IngestionChannel.Webhook, T0, system: contoso);
        fact.Id = 9;
        var result = DomainTranslator.Translate([new TranslationInput(fact, router.Route(fact), ObservedFactKeys.Extract(fact))], router.Registry,
            asOf: T0.AddMinutes(20), provenance: [new ReleaseProvenance("contoso", "storefront", "2.0.1", "c0ffee1")]);
        var delivered = Assert.Single(result.Events, e => e.Type == DomainEventTypes.ChangeDelivered);
        Assert.Equal(("Storefront", "prod"), (delivered.Deployable, delivered.Stage));
    }

    [Fact]
    public void ARedeployOfADeliveredVersionIsNotASecondDelivery()
    {
        var result = Translate(T0.AddHours(2), [UiProvenance], Deploy("Prod", T0), Deploy("Prod", T0.AddHours(1), id: "Deployments-72"));

        Assert.Single(result.Events, e => e.Type == DomainEventTypes.ChangeDelivered);
        Assert.Equal(2, result.Events.Count(e => e.Type == DomainEventTypes.RolledOut && e.Stage == "prod"));
    }

    [Fact]
    public void ARollbackToAnOlderVersionIsNotADelivery()
    {
        var older = new ReleaseProvenance("cmdemo1", "app-ui", "1.0.179", "0ld0000");
        var result = Translate(T0.AddHours(2), [UiProvenance, older],
            Deploy("Prod", T0), Deploy("Prod", T0.AddHours(1), version: "1.0.179", id: "Deployments-72"));

        var delivered = Assert.Single(result.Events, e => e.Type == DomainEventTypes.ChangeDelivered);
        Assert.Equal("1.0.180", delivered.Version);
    }

    [Theory]
    [InlineData("merge12")]
    [InlineData("MERGE1234")]
    public void AShortCommitMatchesTheMergeByPrefix(string commit)
    {
        var merged = TranslationFixtures.PullRequest("closed", 2194, merged: true, T0.AddHours(-2));
        var delivered = Assert.Single(Translate(T0.AddMinutes(20), [UiProvenance with { Commit = commit }], merged, Deploy("Prod", T0)).Events,
            e => e.Type == DomainEventTypes.ChangeDelivered);
        Assert.Equal(2194, delivered.PullRequest);
    }

    [Fact]
    public void ARuleThatLeavesAListOutHasItEmpty()
    {
        var json = File.ReadAllText(PlatformDefinitionTests.ContosoPath()).Replace(
            "{ \"pipelineId\": \"api\", \"nameTokens\": [\"api\"], \"nameContains\": [], \"resourceGroups\": [] }",
            "{ \"pipelineId\": \"api\", \"nameTokens\": [\"api\"] }",
            StringComparison.Ordinal);
        var contoso = PlatformDefinition.FromJson(json);
        Assert.Equal("api", contoso.ResolveAzureResource("ca-contoso-api-dev", "rg-contoso-dev").PipelineId);
        Assert.Equal("system", contoso.ResolveAzureResource("kv-contoso-dev", "rg-contoso-dev").PipelineId);
    }

    [Theory]
    [InlineData("{ \"pipelineId\": \"api\" }", "needs nameTokens, nameContains or resourceGroups")]
    [InlineData("{ \"pipelineId\": \"api\", \"nameContains\": [\"\"] }", "has a blank value")]
    [InlineData("{ \"pipelineId\": \"api\", \"nameTokens\": [\" \"] }", "has a blank value")]
    public void ARuleThatWouldMatchNothingOrEverythingFailsAtStartup(string rule, string message)
    {
        var json = File.ReadAllText(PlatformDefinitionTests.ContosoPath()).Replace(
            "{ \"pipelineId\": \"api\", \"nameTokens\": [\"api\"], \"nameContains\": [], \"resourceGroups\": [] }", rule, StringComparison.Ordinal);
        var error = Assert.Throws<InvalidOperationException>(() => PlatformDefinition.FromJson(json));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARevisionFactIsResolvedWithItsResourceGroup()
    {
        var json = File.ReadAllText(PlatformDefinitionTests.ContosoPath()).Replace(
            "{ \"pipelineId\": \"api\", \"nameTokens\": [\"api\"], \"nameContains\": [], \"resourceGroups\": [] }",
            "{ \"pipelineId\": \"api\", \"resourceGroups\": [\"rg-contoso-orders\"] }",
            StringComparison.Ordinal);
        var contoso = PlatformDefinition.FromJson(json);
        var router = new SystemRouter(new SystemRegistry([contoso]));
        var fact = TranslationFixtures.Fact(EventSourceKind.Azure, "twin.azure.revision.changed", "ca-contoso-orders-prod/ca-contoso-orders-prod--r2", T0,
            stage: "prod", subjectType: "containerAppRevision",
            payload: JsonSerializer.Serialize(new { ResourceGroup = "rg-contoso-orders", ResourceName = "ca-contoso-orders-prod" }));

        Assert.Equal("rg-contoso-orders", ObservedFactKeys.Extract(fact).ResourceGroup);
        var result = DomainTranslator.Translate([new TranslationInput(fact, FactRoute.ForSystem("contoso", null, null, "contoso"), ObservedFactKeys.Extract(fact))], router.Registry, asOf: T0);
        Assert.All(result.Events, e => Assert.Equal("api", e.PipelineId));
        Assert.NotEmpty(result.Events);
    }

    [Theory]
    [InlineData("ca-cmdemo1-twin-ui", "twin-observer")]
    [InlineData("CA-CMDEMO1-PROD-UI", "app-ui")]
    [InlineData("KVCMDEMO1TWINABCDE", "twin-observer")]
    public void TheTwinRuleComesFirstAndMatchingIgnoresCase(string name, string pipeline)
        => Assert.Equal(pipeline, PlatformDefinition.Cmdemo1().ResolveAzureResource(name, "rg-cmdemo1-nonprod").PipelineId);

    [Fact]
    public void AResourceGroupAloneWithoutANameUsesTheGroupRules()
    {
        var json = File.ReadAllText(PlatformDefinitionTests.ContosoPath()).Replace(
            "{ \"pipelineId\": \"api\", \"nameTokens\": [\"api\"], \"nameContains\": [], \"resourceGroups\": [] }",
            "{ \"pipelineId\": \"api\", \"resourceGroups\": [\"rg-contoso-orders\"] }",
            StringComparison.Ordinal);
        Assert.Equal("api", PlatformDefinition.FromJson(json).ResolveAzureResource(null, "rg-contoso-orders").PipelineId);
        Assert.Equal("api", PlatformDefinition.FromJson(json).ResolveAzureResource(" ", "RG-CONTOSO-ORDERS").PipelineId);
    }
}
