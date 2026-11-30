using System.Text.Json;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Normalization;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Systems;
using DigitalTwin.Core.Translation;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>Step 2 of the anti-corruption layer (#75 slice 1): routed facts become domain events in the system's language.</summary>
public sealed class TranslationTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-29T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    // ---------------- Builds ----------------

    [Fact]
    public void EveryBuildIsReportedGreenRedAndCanceled()
    {
        var result = TranslationFixtures.Translate(
            TranslationFixtures.Run(101, "success", T0),
            TranslationFixtures.Run(102, "failure", T0.AddMinutes(10)),
            TranslationFixtures.Run(103, "cancelled", T0.AddMinutes(20)));

        var builds = result.Events.Where(e => e.Type is DomainEventTypes.BuildSucceeded or DomainEventTypes.BuildFailed or DomainEventTypes.BuildCanceled).ToList();
        Assert.Equal([DomainEventTypes.BuildSucceeded, DomainEventTypes.BuildFailed, DomainEventTypes.BuildCanceled], builds.Select(b => b.Type));
        Assert.All(builds, b =>
        {
            Assert.Equal("Work Orders UI", b.Deployable);
            Assert.Equal("app-ui", b.PipelineId);
            Assert.Equal("cmdemo1", b.SystemId);
            Assert.Equal("abcdef1234567890", b.Commit);
            Assert.Equal(480, b.DurationSeconds);
        });
        Assert.Equal("Work Orders UI build succeeded (abcdef1)", builds[0].Title);
        Assert.Equal("cmdemo1-workorders:run:102:1", builds[1].BuildId);
    }

    [Fact]
    public void AFailedBuildNamesItsFailingStepAndListsStepsWithKinds()
    {
        var result = TranslationFixtures.Translate(
            TranslationFixtures.Job(5001, 102, "Build", "success", T0),
            TranslationFixtures.Job(5002, 102, "Unit tests", "failure", T0.AddMinutes(2)),
            TranslationFixtures.Job(5003, 102, "Qodana", "skipped", T0.AddMinutes(3)),
            TranslationFixtures.Run(102, "failure", T0.AddMinutes(4)));

        var failed = Assert.Single(result.Events, e => e.Type == DomainEventTypes.BuildFailed);
        Assert.Equal(["Unit tests"], failed.DecidingSteps);
        Assert.EndsWith("at Unit tests", failed.Title, StringComparison.Ordinal);

        var steps = result.Events.Where(e => e.Type == DomainEventTypes.BuildStepCompleted).OrderBy(e => e.OccurredAt).ToList();
        Assert.Equal([StepKinds.Compile, StepKinds.UnitTests, StepKinds.StaticAnalysis], steps.Select(s => s.StepKind));
        Assert.Equal([StepOutcomes.Passed, StepOutcomes.Failed, StepOutcomes.Skipped], steps.Select(s => s.Outcome));
        Assert.All(steps, s => Assert.Equal("cmdemo1-workorders:run:102:1", s.BuildId));
        Assert.Equal(60, steps[0].DurationSeconds);
    }

    [Theory]
    [InlineData("Acceptance tests (Playwright)", StepKinds.AcceptanceTests)]
    [InlineData("integration-build", StepKinds.IntegrationTests)]
    [InlineData("Architecture rules", StepKinds.ArchitectureRules)]
    [InlineData("Coverage ratchet + CRAP", StepKinds.CoverageRatchet)]
    [InlineData("CodeQL", StepKinds.SecurityScan)]
    [InlineData("gitleaks", StepKinds.SecurityScan)]
    [InlineData("build-and-test", StepKinds.Compile)]
    [InlineData("publish-image", StepKinds.Other)]
    [InlineData(null, StepKinds.Other)]
    public void BuildStepKindsComeFromTheStepName(string? name, string kind)
        => Assert.Equal(kind, TranslationRules.ClassifyBuildStep(name));

    [Fact]
    public void AWebhookAndAPollOfTheSameRunGiveOneBuildEventWithBothAsEvidence()
    {
        var webhook = TranslationFixtures.Run(102, "failure", T0);
        var poll = TranslationFixtures.PolledRun(102, "failure", T0);
        var result = TranslationFixtures.Translate(webhook, poll);

        var failed = Assert.Single(result.Events, e => e.Type == DomainEventTypes.BuildFailed);
        Assert.Equal(2, failed.EvidenceKeys.Count);
        Assert.Equal(1, result.Dispositions.Count(d => d.Outcome == TranslationOutcome.Translated));
        Assert.Equal(1, result.Dispositions.Count(d => d.Outcome == TranslationOutcome.Correlated && d.DomainEventId == failed.Id));
    }

    // ---------------- Deployments ----------------

    [Fact]
    public void EveryDeploymentIsReportedPerStageWithItsVersion()
    {
        var result = TranslationFixtures.Translate(
            TranslationFixtures.Octopus("DeploymentQueued", "Deploy to TDD queued for cmdemo1-ui release 1.0.168 to TDD", "Deployments-11", "TDD", T0),
            TranslationFixtures.Octopus("DeploymentStarted", "Deploy to TDD started for cmdemo1-ui release 1.0.168 to TDD", "Deployments-11", "TDD", T0.AddMinutes(1)),
            TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to TDD succeeded for cmdemo1-ui release 1.0.168 to TDD", "Deployments-11", "TDD", T0.AddMinutes(6)),
            TranslationFixtures.Octopus("DeploymentFailed", "Deploy to UAT failed for cmdemo1-ui release 1.0.167 to UAT", "Deployments-12", "UAT", T0.AddMinutes(7)),
            TranslationFixtures.Octopus("DeploymentCanceled", "Deploy to UAT canceled for cmdemo1-ui release 1.0.169 to UAT", "Deployments-13", "UAT", T0.AddMinutes(8)));

        var deploys = result.Events.Where(e => e.DeploymentId is not null).ToList();
        Assert.Equal(
            [DomainEventTypes.DeploymentQueued, DomainEventTypes.DeploymentStarted, DomainEventTypes.DeploymentSucceeded, DomainEventTypes.DeploymentFailed, DomainEventTypes.DeploymentCanceled],
            deploys.Select(d => d.Type));
        Assert.All(deploys, d => Assert.Equal("Work Orders UI", d.Deployable));
        Assert.Equal(["tdd", "tdd", "tdd", "uat", "uat"], deploys.Select(d => d.Stage));
        Assert.Equal("1.0.168", deploys[2].Version);
        Assert.Equal("Work Orders UI 1.0.168 deployment to TDD succeeded", deploys[2].Title);
        Assert.Equal("Deployments-12", deploys[3].DeploymentId);
    }

    [Fact]
    public void AGuidedFailureIsADeploymentFailure()
    {
        var result = TranslationFixtures.Translate(
            TranslationFixtures.Octopus("GuidedFailureInterruptionRaised", "Guided failure raised for cmdemo1-ui release 1.0.170 to UAT", "Deployments-20", "UAT", T0));
        var failed = Assert.Single(result.Events);
        Assert.Equal(DomainEventTypes.DeploymentFailed, failed.Type);
        Assert.Equal("1.0.170", failed.Version);
    }

    [Fact]
    public void AProdSignOffIsAStepOfItsDeploymentWaitingThenAnswered()
    {
        var result = TranslationFixtures.Translate(
            TranslationFixtures.Octopus("ManualInterventionInterruptionRaised", "Manual intervention raised for cmdemo1-ui release 1.0.166 to Prod", "Deployments-30", "Prod", T0),
            TranslationFixtures.Octopus("Modified", "Interruption submitted for cmdemo1-ui release 1.0.166 to Prod", "Deployments-30", "Prod", T0.AddMinutes(9), user: "jeffrey", extraRelated: ["Interruptions-4"], submitted: true),
            TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to Prod succeeded for cmdemo1-ui release 1.0.166 to Prod", "Deployments-30", "Prod", T0.AddMinutes(15)));

        var waiting = Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentStepStarted);
        Assert.Equal(StepKinds.SignOffGate, waiting.StepKind);
        Assert.Equal(StepOutcomes.Waiting, waiting.Outcome);
        Assert.Equal("1.0.166", waiting.Version);
        Assert.Equal("Deployments-30", waiting.DeploymentId);
        Assert.Equal("Prod sign-off waiting for Work Orders UI 1.0.166", waiting.Title);

        var answered = Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentStepCompleted);
        Assert.Equal("jeffrey", answered.Actor);
        Assert.Contains("answered by jeffrey", answered.Title, StringComparison.Ordinal);

        var succeeded = Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentSucceeded);
        Assert.Equal(["Sign-off"], succeeded.DecidingSteps);
    }

    [Fact]
    public void AProjectSlugOnlyMatchesAsAWholeToken()
    {
        var registry = SystemFixtures.TwoSystems();
        var fact = TranslationFixtures.Fact(EventSourceKind.Octopus, "dev.cdevents.service.deployed", "Deployments-81", T0,
            summary: "Deploy to dev succeeded for contoso-web-beta release 1.0.0 to dev", stage: "dev");
        var ev = Assert.Single(DomainTranslator.Translate([new TranslationInput(fact, FactRoute.ForSystem("contoso", null, null, "contoso"), FactKeys.None)], registry).Events);
        Assert.NotEqual("Storefront", ev.Deployable);
    }

    // ---------------- Promotion ----------------

    [Fact]
    public void AReleaseLiveInUatThenSucceededInProdIsPromotedToProd()
    {
        var result = TranslationFixtures.Translate(
            TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to UAT succeeded for cmdemo1-ui release 1.0.166 to UAT", "Deployments-40", "UAT", T0),
            TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to Prod succeeded for cmdemo1-ui release 1.0.166 to Prod", "Deployments-41", "Prod", T0.AddHours(2)));

        var promoted = Assert.Single(result.Events, e => e.Type == DomainEventTypes.ReleasePromoted);
        Assert.Equal("Work Orders UI 1.0.166 promoted to Prod", promoted.Title);
        Assert.Equal("prod", promoted.Stage);
        Assert.Equal(2, promoted.EvidenceKeys.Count);
    }

    [Fact]
    public void ASuccessInTheFirstStageOrWithoutTheEarlierStageIsNotAPromotion()
    {
        var result = TranslationFixtures.Translate(
            TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to TDD succeeded for cmdemo1-ui release 1.0.171 to TDD", "Deployments-50", "TDD", T0),
            TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to Prod succeeded for cmdemo1-ui release 1.0.171 to Prod", "Deployments-51", "Prod", T0.AddHours(1)));
        Assert.DoesNotContain(result.Events, e => e.Type == DomainEventTypes.ReleasePromoted);
    }

    // ---------------- Change ----------------

    [Fact]
    public void PullRequestsBecomeChangeEvents()
    {
        var result = TranslationFixtures.Translate(
            TranslationFixtures.PullRequest("opened", 12, merged: false, T0),
            TranslationFixtures.PullRequest("synchronize", 12, merged: false, T0.AddMinutes(5)),
            TranslationFixtures.Review(12, "approved", T0.AddMinutes(10)),
            TranslationFixtures.PullRequest("closed", 12, merged: true, T0.AddMinutes(15)),
            TranslationFixtures.PullRequest("closed", 13, merged: false, T0.AddMinutes(16)));

        Assert.Equal(
            [DomainEventTypes.ChangeProposed, DomainEventTypes.ChangeUpdated, DomainEventTypes.ChangeReviewed, DomainEventTypes.ChangeMerged, DomainEventTypes.ChangeAbandoned],
            result.Events.Select(e => e.Type));
        Assert.Equal("Work Orders UI: change #12 merged", result.Events[3].Title);
        Assert.Equal("merge123", result.Events[3].Commit);
        Assert.Equal("approved", result.Events[2].Outcome);
        Assert.All(result.Events, e => Assert.NotNull(e.PullRequest));
    }

    // ---------------- Unrecognized and ignored ----------------

    [Fact]
    public void AnAzureWriteNoDeploymentExplainsIsAnUnrecognizedChangeNamingResourceActorAndTime()
    {
        var write = TranslationFixtures.AzureWrite("stcmdemo1tdd", "rg-cmdemo1-nonprod", "someone@contoso.com", T0);
        var result = TranslationFixtures.Translate(write);

        var change = Assert.Single(result.Events);
        Assert.Equal(DomainEventTypes.UnrecognizedInfrastructureChange, change.Type);
        Assert.Contains("stcmdemo1tdd", change.Title, StringComparison.Ordinal);
        Assert.Contains("someone@contoso.com", change.Title, StringComparison.Ordinal);
        Assert.Equal(T0, change.OccurredAt);
        Assert.Equal("tdd", change.Stage);
        Assert.Equal(TranslationOutcome.Unrecognized, Assert.Single(result.Dispositions).Outcome);
    }

    [Fact]
    public void AnAzureWriteDuringADeploymentToTheSameStageIsPartOfThatDeployment()
    {
        var result = TranslationFixtures.Translate(
            TranslationFixtures.Octopus("DeploymentStarted", "Deploy to TDD started for cmdemo1-ui release 1.0.172 to TDD", "Deployments-60", "TDD", T0),
            TranslationFixtures.AzureWrite("ca-cmdemo1-ui-tdd", "rg-cmdemo1-nonprod", "octopus-sp", T0.AddMinutes(3)),
            TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to TDD succeeded for cmdemo1-ui release 1.0.172 to TDD", "Deployments-60", "TDD", T0.AddMinutes(6)),
            TranslationFixtures.AzureWrite("stcmdemo1uat", "rg-cmdemo1-nonprod", "octopus-sp", T0.AddMinutes(4)));

        var succeeded = Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentSucceeded);
        Assert.Equal(2, succeeded.EvidenceKeys.Count);
        Assert.Contains(result.Dispositions, d => d.Outcome == TranslationOutcome.Correlated && d.DomainEventId == succeeded.Id);
        var unexplained = Assert.Single(result.Events, e => e.Type == DomainEventTypes.UnrecognizedInfrastructureChange);
        Assert.Equal("uat", unexplained.Stage);
    }

    [Fact]
    public void TheTwinsOwnRowsAndPingsAreIgnoredWithReasons()
    {
        var ping = GitHubEventNormalizer.NormalizeWebhook("ping", "d-ping", TranslationFixtures.RepoJson("cmdemo1-workorders"), T0);
        var drift = TranslationFixtures.Fact(EventSourceKind.Twin, "twin.drift.detected", "drift-1", T0);
        var result = TranslationFixtures.Translate(ping, drift);

        Assert.Empty(result.Events);
        Assert.All(result.Dispositions, d =>
        {
            Assert.Equal(TranslationOutcome.Ignored, d.Outcome);
            Assert.False(string.IsNullOrWhiteSpace(d.Reason));
        });
    }

    [Fact]
    public void EveryFactGetsExactlyOneDisposition()
    {
        var facts = new[]
        {
            TranslationFixtures.Run(201, "success", T0),
            TranslationFixtures.Job(6001, 201, "Unit tests", "success", T0),
            TranslationFixtures.AzureWrite("stcmdemo1tdd", "rg-cmdemo1-nonprod", "x", T0),
            TranslationFixtures.Fact(EventSourceKind.Octopus, "twin.octopus.process.changed", "Projects-1", T0),
            TranslationFixtures.Fact(EventSourceKind.GitHub, "twin.github.issue_comment.created", "c-1", T0),
            TranslationFixtures.Fact(EventSourceKind.GitHub, "something.nobody.mapped", "n-1", T0)
        };
        var result = TranslationFixtures.Translate(facts);

        Assert.Equal(facts.Length, result.Dispositions.Count);
        Assert.Equal(facts.Select(f => f.IdempotencyKey).Order(StringComparer.Ordinal), result.Dispositions.Select(d => d.IdempotencyKey).Order(StringComparer.Ordinal));
        Assert.Contains(result.Dispositions, d => d.RuleId == TranslationRules.NoRuleId && d.Outcome == TranslationOutcome.Unrecognized);
        Assert.Contains(result.Dispositions, d => d.RuleId == TranslationRules.OctopusConfigChanged && d.Outcome == TranslationOutcome.Unrecognized);
    }

    [Fact]
    public void FactsNoSystemClaimsAreUnrecognizedButNotTranslatedIntoAnySystem()
    {
        var stray = TranslationFixtures.Fact(EventSourceKind.GitHub, "dev.cdevents.change.created", "stray#1", T0, url: "https://github.com/someone-else/stray-repo/pull/1");
        var result = TranslationFixtures.Translate(stray);
        Assert.Empty(result.Events);
        var d = Assert.Single(result.Dispositions);
        Assert.Equal(TranslationOutcome.Unrecognized, d.Outcome);
        Assert.Equal(TranslationRules.UnclaimedRuleId, d.RuleId);
    }

    [Fact]
    public void TheTwinsOwnRepositoryIsPlatformAndIgnored()
    {
        var twinRun = TranslationFixtures.Run(301, "success", T0, repo: "cmdemo1-digitaltwin");
        var result = TranslationFixtures.Translate(twinRun);
        Assert.Empty(result.Events);
        Assert.Equal(TranslationRules.PlatformOwnRuleId, Assert.Single(result.Dispositions).RuleId);
    }

    [Fact]
    public void AzureWritesToTheTwinsOwnResourcesAreIgnoredNotUnrecognized()
    {
        var result = TranslationFixtures.Translate(TranslationFixtures.AzureWrite("ca-cmdemo1-twin", "rg-cmdemo1-nonprod", "deployer", T0));
        Assert.Empty(result.Events);
        Assert.Equal(TranslationRules.PlatformOwnRuleId, Assert.Single(result.Dispositions).RuleId);
    }

    // ---------------- Determinism ----------------

    [Fact]
    public void TranslatingTwiceOrInAnotherOrderGivesIdenticalEventsAndIds()
    {
        var facts = new List<ObservedEvent>
        {
            TranslationFixtures.Job(7001, 401, "Unit tests", "failure", T0),
            TranslationFixtures.Run(401, "failure", T0.AddMinutes(1)),
            TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to UAT succeeded for cmdemo1-ui release 1.0.180 to UAT", "Deployments-70", "UAT", T0.AddMinutes(2)),
            TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to Prod succeeded for cmdemo1-ui release 1.0.180 to Prod", "Deployments-71", "Prod", T0.AddMinutes(3)),
            TranslationFixtures.AzureWrite("stcmdemo1tdd", "rg-cmdemo1-nonprod", "x", T0.AddMinutes(4))
        };
        var first = TranslationFixtures.Translate([.. facts]);
        facts.Reverse();
        var second = TranslationFixtures.Translate([.. facts]);
        var third = TranslationFixtures.Translate([.. facts, .. facts]);

        Assert.Equal(Snapshot(first), Snapshot(second));
        Assert.Equal(Snapshot(first), Snapshot(third));
        Assert.All(first.Events, e => Assert.StartsWith("de-", e.Id, StringComparison.Ordinal));
        Assert.Equal(first.Events.Count, first.Events.Select(e => e.Id).Distinct().Count());
    }

    private static string Snapshot(TranslationResult result)
        => JsonSerializer.Serialize(result.Events.Select(e => new { e.Id, e.Type, e.Title, e.DecidingSteps, e.EvidenceKeys }));

    // ---------------- Rules from the definition and multi-system ----------------

    [Fact]
    public void ContosoEventsUseContososDeployableAndStageNamesWithNoCodeChange()
    {
        var registry = SystemFixtures.TwoSystems();
        var deploy = TranslationFixtures.Fact(EventSourceKind.Octopus, "dev.cdevents.service.deployed", "Deployments-77", T0,
            summary: "Deploy to dev succeeded for contoso-web release 3.1.0 to dev", stage: "dev");
        var result = DomainTranslator.Translate([new TranslationInput(deploy, FactRoute.ForSystem("contoso", null, null, "contoso"), FactKeys.None)], registry);

        var ev = Assert.Single(result.Events);
        Assert.Equal("contoso", ev.SystemId);
        Assert.Equal("Storefront", ev.Deployable);
        Assert.Equal("dev", ev.Stage);
        Assert.Equal("Storefront 3.1.0 deployment to DEV succeeded", ev.Title);
    }

    [Fact]
    public void TwoSystemsDeployingTheSameVersionAtOnceNeverShareEvidence()
    {
        var registry = SystemFixtures.TwoSystems();
        var cmdemo1 = TranslationFixtures.Fact(EventSourceKind.Octopus, "dev.cdevents.service.deployed", "Deployments-90", T0,
            summary: "Deploy to Prod succeeded for cmdemo1-ui release 1.0.166 to Prod", stage: "prod");
        var contoso = TranslationFixtures.Fact(EventSourceKind.Octopus, "dev.cdevents.service.deployed", "Deployments-90", T0,
            summary: "Deploy to prod succeeded for contoso-api release 1.0.166 to prod", stage: "prod");
        var result = DomainTranslator.Translate(
        [
            new TranslationInput(cmdemo1, FactRoute.ForSystem("cmdemo1", null, null, "cmdemo1"), FactKeys.None),
            new TranslationInput(contoso, FactRoute.ForSystem("contoso", null, null, "contoso"), FactKeys.None)
        ], registry);

        Assert.Equal(2, result.Events.Count);
        var mine = Assert.Single(result.Events, e => e.SystemId == "cmdemo1");
        var theirs = Assert.Single(result.Events, e => e.SystemId == "contoso");
        Assert.Equal([cmdemo1.IdempotencyKey], mine.EvidenceKeys);
        Assert.Equal([contoso.IdempotencyKey], theirs.EvidenceKeys);
        Assert.Equal("Orders API", theirs.Deployable);
        Assert.NotEqual(mine.Id, theirs.Id);
    }

    // ---------------- Catalog coverage ----------------

    public static TheoryData<string> CatalogTypes()
    {
        var data = new TheoryData<string>();
        var types = SourceEventCatalog.Mappings.Select(m => m.TwinEventType)
            .Concat(["twin.azure.revision.changed", "twin.azure.resource.create", "twin.azure.resource.update", "twin.azure.resource.delete",
                "dev.cdevents.incident.detected", "twin.drift.detected", "twin.state.observed", "dev.cdevents.pipelineRun.finished"])
            .Where(t => !t.Contains('{', StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        foreach (var type in types)
        {
            data.Add(type);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(CatalogTypes))]
    public void EveryJournaledFactTypeHasAnExplicitDecision(string eventType)
        => Assert.NotNull(TranslationRules.Find(eventType));

    [Fact]
    public void RuleIdsAreUniquePerMatchAndEveryEventTypeIsInTheCatalog()
    {
        Assert.Equal(TranslationRules.All.Count, TranslationRules.All.Select(r => r.Match).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(DomainEventTypes.All.Count, DomainEventTypes.All.Distinct(StringComparer.Ordinal).Count());
    }

    // ---------------- Step-1 keys ----------------

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"workflow_run\": 5}")]
    public void KeysFromAMalformedPayloadAreEmptyNeverAnError(string payload)
    {
        var fact = TranslationFixtures.Fact(EventSourceKind.GitHub, "dev.cdevents.pipelineRun.finished", "r:run:1", T0, payload: payload, subjectType: "pipelineRun");
        var keys = ObservedFactKeys.Extract(fact);
        Assert.Null(keys.RunAttempt);
        Assert.Null(keys.Commit);
    }

    [Fact]
    public void KeysAreReadFromWebhookAndPollShapes()
    {
        var webhook = ObservedFactKeys.Extract(TranslationFixtures.Run(55, "success", T0));
        var poll = ObservedFactKeys.Extract(TranslationFixtures.PolledRun(55, "success", T0));
        var job = ObservedFactKeys.Extract(TranslationFixtures.Job(9, 55, "Unit tests", "success", T0));
        var azure = ObservedFactKeys.Extract(TranslationFixtures.AzureWrite("stx", "rg-cmdemo1-nonprod", "a", T0));

        Assert.Equal((55L, 1, "abcdef1234567890"), (webhook.RunId!.Value, webhook.RunAttempt!.Value, webhook.Commit!));
        Assert.Equal(webhook.RunId, poll.RunId);
        Assert.Equal(webhook.RunStartedAt, poll.RunStartedAt);
        Assert.Equal((55L, "Unit tests"), (job.RunId!.Value, job.StepName!));
        Assert.Equal("rg-cmdemo1-nonprod", azure.ResourceGroup);
        Assert.Same(FactKeys.None, ObservedFactKeys.Extract(TranslationFixtures.Fact(EventSourceKind.Octopus, "x", "y", T0)));
    }

    // ---------------- Onion ----------------

    [Fact]
    public void TranslationNeverReadsVendorJsonOrNormalizers()
    {
        var dir = Path.Combine(TranslationFixtures.RepoRoot(), "src", "DigitalTwin.Core", "Translation");
        var offenders = Directory.GetFiles(dir, "*.cs")
            .Where(f => File.ReadAllText(f) is var text
                && (text.Contains("System.Text.Json", StringComparison.Ordinal) || text.Contains("JsonDocument", StringComparison.Ordinal) || text.Contains("Core.Normalization", StringComparison.Ordinal)))
            .Select(Path.GetFileName)
            .ToList();
        Assert.True(offenders.Count == 0, $"Core/Translation must not parse vendor payloads: {string.Join(", ", offenders)}");
    }
}

internal static class TranslationFixtures
{
    private const string Org = "clearmeasure-aisf-sample-apps";
    private static int _sequence;

    public static TranslationResult Translate(params ObservedEvent[] facts)
    {
        var router = new SystemRouter(new SystemRegistry([PlatformDefinition.Cmdemo1()]));
        return DomainTranslator.Translate(facts.Select(f => new TranslationInput(f, router.Route(f), ObservedFactKeys.Extract(f))), router.Registry);
    }

    public static string RepoJson(string repo) => $$$"""{"repository":{"name":"{{{repo}}}","full_name":"{{{Org}}}/{{{repo}}}","html_url":"https://github.com/{{{Org}}}/{{{repo}}}"}}""";

    public static ObservedEvent Run(long runId, string conclusion, DateTimeOffset finished, string repo = "cmdemo1-workorders")
    {
        var json = $$$"""
            {"action":"completed","workflow_run":{"id":{{{runId}}},"name":"Build","status":"completed","conclusion":"{{{conclusion}}}",
             "head_sha":"abcdef1234567890","head_branch":"main","run_attempt":1,
             "run_started_at":"{{{Iso(finished.AddMinutes(-8))}}}","updated_at":"{{{Iso(finished)}}}",
             "html_url":"https://github.com/{{{Org}}}/{{{repo}}}/actions/runs/{{{runId}}}","pull_requests":[]},
             "repository":{"name":"{{{repo}}}","full_name":"{{{Org}}}/{{{repo}}}"}}
            """;
        return WithId(GitHubEventNormalizer.NormalizeWebhook("workflow_run", $"d-run-{runId}-{Next()}", json, finished));
    }

    /// <summary>The same run as the GitHub poller records it (runs API object, its own idempotency key).</summary>
    public static ObservedEvent PolledRun(long runId, string conclusion, DateTimeOffset finished, string repo = "cmdemo1-workorders")
    {
        var json = $$$"""
            {"id":{{{runId}}},"name":"Build","status":"completed","conclusion":"{{{conclusion}}}","head_sha":"abcdef1234567890","head_branch":"main",
             "run_attempt":1,"run_started_at":"{{{Iso(finished.AddMinutes(-8))}}}","updated_at":"{{{Iso(finished)}}}",
             "html_url":"https://github.com/{{{Org}}}/{{{repo}}}/actions/runs/{{{runId}}}"}
            """;
        return WithId(new ObservedEvent
        {
            EventId = $"ghrun-{runId}",
            IdempotencyKey = $"gh-run:{repo}:{runId}:completed",
            Source = EventSourceKind.GitHub,
            SourceEventId = runId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            EventType = "dev.cdevents.pipelineRun.finished",
            SubjectType = "pipelineRun",
            SubjectId = $"{repo}:run:{runId}",
            Predicate = "finished",
            OccurredAt = finished,
            IngestedAt = finished,
            Channel = IngestionChannel.Poll,
            ChainId = "sha:abcdef1234567890",
            Outcome = conclusion == "success" ? EventOutcome.Success : conclusion == "failure" ? EventOutcome.Failure : EventOutcome.Canceled,
            Summary = $"[{repo}/main] Build {conclusion}",
            SourceUrl = $"https://github.com/{Org}/{repo}/actions/runs/{runId}",
            PayloadJson = json
        });
    }

    public static ObservedEvent Job(long jobId, long runId, string name, string conclusion, DateTimeOffset completed, string repo = "cmdemo1-workorders")
    {
        var json = $$$"""
            {"action":"completed","workflow_job":{"id":{{{jobId}}},"run_id":{{{runId}}},"run_attempt":1,"name":"{{{name}}}","conclusion":"{{{conclusion}}}",
             "head_sha":"abcdef1234567890","started_at":"{{{Iso(completed.AddMinutes(-1))}}}","completed_at":"{{{Iso(completed)}}}",
             "html_url":"https://github.com/{{{Org}}}/{{{repo}}}/actions/runs/{{{runId}}}/job/{{{jobId}}}"},
             "repository":{"name":"{{{repo}}}","full_name":"{{{Org}}}/{{{repo}}}"}}
            """;
        return WithId(GitHubEventNormalizer.NormalizeWebhook("workflow_job", $"d-job-{jobId}-{Next()}", json, completed));
    }

    public static ObservedEvent PullRequest(string action, int number, bool merged, DateTimeOffset at, string repo = "cmdemo1-workorders")
    {
        var json = $$$"""
            {"action":"{{{action}}}","number":{{{number}}},"pull_request":{"number":{{{number}}},"title":"Change {{{number}}}","merged":{{{(merged ? "true" : "false")}}},
             "merge_commit_sha":"merge123","head":{"sha":"head456","ref":"feature"},"html_url":"https://github.com/{{{Org}}}/{{{repo}}}/pull/{{{number}}}",
             "updated_at":"{{{Iso(at)}}}"},"repository":{"name":"{{{repo}}}","full_name":"{{{Org}}}/{{{repo}}}"}}
            """;
        return WithId(GitHubEventNormalizer.NormalizeWebhook("pull_request", $"d-pr-{number}-{Next()}", json, at));
    }

    public static ObservedEvent Review(int number, string state, DateTimeOffset at, string repo = "cmdemo1-workorders")
    {
        var json = $$$"""
            {"action":"submitted","review":{"state":"{{{state}}}","submitted_at":"{{{Iso(at)}}}","html_url":"https://github.com/{{{Org}}}/{{{repo}}}/pull/{{{number}}}#r1"},
             "pull_request":{"number":{{{number}}},"html_url":"https://github.com/{{{Org}}}/{{{repo}}}/pull/{{{number}}}","head":{"sha":"head456"}},
             "repository":{"name":"{{{repo}}}","full_name":"{{{Org}}}/{{{repo}}}"}}
            """;
        return WithId(GitHubEventNormalizer.NormalizeWebhook("pull_request_review", $"d-rv-{number}-{Next()}", json, at));
    }

    public static ObservedEvent Octopus(string category, string message, string deploymentId, string environment, DateTimeOffset at,
        string user = "system", string[]? extraRelated = null, bool submitted = false)
    {
        var related = new List<string> { deploymentId, "Projects-1", "Environments-9", "ServerTasks-77" };
        related.AddRange(extraRelated ?? []);
        var element = JsonSerializer.Serialize(new
        {
            Id = $"Events-{Next()}",
            Category = category,
            Message = submitted ? $"Submitted interruption: {message}" : message,
            Occurred = Iso(at),
            Username = user,
            RelatedDocumentIds = related
        });
        using var doc = JsonDocument.Parse(element);
        return WithId(OctopusEventNormalizer.NormalizeAuditEventElement(doc.RootElement, "https://clearmeasure.octopus.app",
            new Dictionary<string, string> { ["Projects-1"] = "cmdemo1-ui" },
            new Dictionary<string, string> { ["Environments-9"] = environment },
            IngestionChannel.Webhook, at));
    }

    public static ObservedEvent AzureWrite(string resourceName, string resourceGroup, string actor, DateTimeOffset at)
    {
        var id = $"/subscriptions/4a4dfa6d-d434-4b9e-8a88-63bbf61cfb69/resourceGroups/{resourceGroup}/providers/Microsoft.Storage/storageAccounts/{resourceName}";
        var json = JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, object>
            {
                ["id"] = $"eg-{Next()}",
                ["eventType"] = "Microsoft.Resources.ResourceWriteSuccess",
                ["subject"] = id,
                ["eventTime"] = Iso(at),
                ["data"] = new Dictionary<string, object>
                {
                    ["resourceUri"] = id,
                    ["operationName"] = "Microsoft.Storage/storageAccounts/write",
                    ["claims"] = new Dictionary<string, string> { ["http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name"] = actor }
                }
            }
        });
        return WithId(Assert.Single(AzureEventNormalizer.NormalizeEventGridWebhook(json, at).Events));
    }

    public static ObservedEvent Fact(EventSourceKind source, string type, string subject, DateTimeOffset at, string? url = null, string? summary = null,
        string? stage = null, string? payload = null, string subjectType = "test")
    {
        var n = Next();
        return WithId(new ObservedEvent
        {
            EventId = $"f-{n}",
            IdempotencyKey = $"{source}:f-{n}".ToLowerInvariant(),
            Source = source,
            SourceEventId = $"f-{n}",
            EventType = type,
            SubjectType = subjectType,
            SubjectId = subject,
            Predicate = "tested",
            OccurredAt = at,
            IngestedAt = at,
            StageName = stage,
            Actor = "tester",
            Summary = summary ?? $"{type} {subject}",
            SourceUrl = url ?? (source == EventSourceKind.GitHub ? $"https://github.com/{Org}/cmdemo1-workorders" : source == EventSourceKind.Octopus ? "https://clearmeasure.octopus.app/app#/Spaces-355" : null),
            PayloadJson = payload ?? "{}"
        });
    }

    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "cmdemo1-digitaltwin.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static ObservedEvent WithId(ObservedEvent e)
    {
        e.Id = Next();
        return e;
    }

    private static int Next() => Interlocked.Increment(ref _sequence);

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
}
