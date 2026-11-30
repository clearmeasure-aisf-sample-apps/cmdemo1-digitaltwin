using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Normalization;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Systems;
using DigitalTwin.Core.Translation;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#75 slice 3b: terminal builds and deployments carry the pipeline shape's expected steps against the steps that ran, and their step metrics.</summary>
public sealed class StepCoverageTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-30T01:20:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly string[] BuildJobs = ["Build", "Unit tests", "Integration Build (SQLite)", "Acceptance Tests", "Security Scan"];

    private static PipelineShape Shape()
        => PipelineFixtures.Shape(PipelineFixtures.Octopus(), new BuildShape("clearmeasure-aisf-sample-apps/cmdemo1-workorders", "Build", ".github/workflows/build.yml", BuildJobs, false));

    private static TranslationResult Translate(IEnumerable<ObservedEvent> facts, PipelineShape? shape = null)
    {
        var router = new SystemRouter(new SystemRegistry([PlatformDefinition.Cmdemo1()]));
        return DomainTranslator.Translate(facts.Select(f => new TranslationInput(f, router.Route(f), ObservedFactKeys.Extract(f))), router.Registry,
            shapes: shape is null ? null : [shape]);
    }

    private static ObservedEvent[] UiProdSteps(string deploymentId, string? fixture = null)
        => [.. (fixture is null ? TaskDetailsFixtures.UiProdSteps()
                : OctopusTaskDetailsParser.Parse(fixture, TaskDetailsFixtures.UiProd, IngestionChannel.Poll, TaskDetailsFixtures.At))
            .Select(s =>
            {
                s.SubjectId = deploymentId;
                s.CorrelationId = deploymentId;
                return s;
            })];

    private static ObservedEvent ProdSucceeded(string deploymentId)
        => TranslationFixtures.Octopus("DeploymentSucceeded", "Deploy to Prod succeeded for cmdemo1-ui release 2.4.2909 to Prod", deploymentId, "Prod", T0.AddMinutes(9));

    // ---------------- Builds ----------------

    [Fact]
    public void ABuildListsExpectedJobsThatDidNotRunAndJobsNotInTheShape()
    {
        var result = Translate([
            TranslationFixtures.Job(5001, 102, "Build", "success", T0),
            TranslationFixtures.Job(5002, 102, "Unit tests", "success", T0.AddMinutes(1)),
            TranslationFixtures.Job(5003, 102, "Acceptance Tests [shard 1/6]", "success", T0.AddMinutes(2)),
            TranslationFixtures.Job(5004, 102, "Acceptance Tests [shard 2/6]", "success", T0.AddMinutes(2)),
            TranslationFixtures.Job(5005, 102, "Security Scan", "skipped", T0.AddMinutes(2)),
            TranslationFixtures.Job(5006, 102, "Lint", "success", T0.AddMinutes(3)),
            TranslationFixtures.Run(102, "success", T0.AddMinutes(4))], Shape());

        var build = Assert.Single(result.Events, e => e.Type == DomainEventTypes.BuildSucceeded);
        var coverage = build.StepCoverage!;
        Assert.Equal(BuildJobs.Order(StringComparer.Ordinal), coverage.Expected);
        Assert.Equal(["Acceptance Tests", "Build", "Unit tests", "Lint"], coverage.Ran);
        Assert.Equal(["Integration Build (SQLite)"], coverage.Missing);
        Assert.Equal(["Security Scan"], coverage.Skipped);
        Assert.Equal(["Lint"], coverage.Unexpected);
        Assert.Empty(coverage.NotReached);
        Assert.False(coverage.IsComplete);
        Assert.Equal(Shape().Fingerprint, coverage.ShapeFingerprint);
        Assert.EndsWith("; expected step not run: Integration Build (SQLite); step not in the pipeline shape: Lint", build.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void ABuildThatRanEveryJobIsComplete()
    {
        var facts = BuildJobs.Select((j, i) => TranslationFixtures.Job(6000 + i, 103, j, "success", T0.AddMinutes(i))).Append(TranslationFixtures.Run(103, "success", T0.AddMinutes(9)));

        var build = Assert.Single(Translate(facts, Shape()).Events, e => e.Type == DomainEventTypes.BuildSucceeded);

        Assert.True(build.StepCoverage!.IsComplete);
        Assert.Equal("Work Orders UI build succeeded (abcdef1)", build.Title);
    }

    [Fact]
    public void NoCoverageWithoutAShapeOrWithoutAnyJobFacts()
    {
        var withoutShape = Translate([TranslationFixtures.Job(5001, 104, "Build", "success", T0), TranslationFixtures.Run(104, "success", T0.AddMinutes(4))]);
        var pollOnly = Translate([TranslationFixtures.Run(105, "success", T0.AddMinutes(4))], Shape());
        var otherWorkflow = Translate([TranslationFixtures.Job(5001, 106, "Build", "success", T0), TranslationFixtures.Run(106, "success", T0.AddMinutes(4), repo: "cmdemo1-dashboard")], Shape());

        Assert.Null(Assert.Single(withoutShape.Events, e => e.Type == DomainEventTypes.BuildSucceeded).StepCoverage);
        Assert.Null(Assert.Single(pollOnly.Events, e => e.Type == DomainEventTypes.BuildSucceeded).StepCoverage);
        Assert.All(otherWorkflow.Events.Where(e => e.Type == DomainEventTypes.BuildSucceeded), e => Assert.Null(e.StepCoverage));
    }

    [Fact]
    public void ATerminalBuildRollsUpItsStepsMetrics()
    {
        var result = Translate([
            BuildStepMetricsTests.Check(9101, "unit-tests", "success", BuildStepMetricsTests.Report("unit-tests", "tests", 107, """ "suite":"unit","tests":{"passed":1198,"failed":0,"skipped":2} """), T0),
            BuildStepMetricsTests.Check(9102, "unit-tests-retry", "success", BuildStepMetricsTests.Report("unit-tests-retry", "tests", 107, """ "suite":"unit","tests":{"passed":1200,"failed":0,"skipped":0} """), T0.AddMinutes(1)),
            BuildStepMetricsTests.Check(9103, "coverage", "success", BuildStepMetricsTests.Report("coverage", "coverage", 107, """ "coverage":{"linePercent":82,"baselinePercent":81} """), T0.AddMinutes(1)),
            TranslationFixtures.Run(107, "success", T0.AddMinutes(4))]);

        var build = Assert.Single(result.Events, e => e.Type == DomainEventTypes.BuildSucceeded);
        Assert.NotNull(build.StepMetrics);
        Assert.Equal(2, build.StepMetrics.Count);
        Assert.Equal(new TestCounts(1200, 0, 0), Assert.Single(build.StepMetrics, m => m.Tests is not null).Tests);
        Assert.Equal(new CoverageMeasure(82, 81), Assert.Single(build.StepMetrics, m => m.Coverage is not null).Coverage);
        Assert.Contains("1,200 passed", build.Title, StringComparison.Ordinal);
        Assert.Contains("82.0% line coverage", build.Title, StringComparison.Ordinal);
    }

    // ---------------- Deployments ----------------

    [Fact]
    public void AProdDeploymentThatRanItsWholeProcessIsComplete()
    {
        var result = Translate([.. UiProdSteps("Deployments-60604"), ProdSucceeded("Deployments-60604")], Shape());

        var deployment = Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentSucceeded);
        var coverage = deployment.StepCoverage!;
        Assert.Contains("Record restore point", coverage.Expected);
        Assert.DoesNotContain("Acceptance tests", coverage.Expected);
        Assert.DoesNotContain("Revert deployable", coverage.Expected);
        Assert.DoesNotContain("Acquire packages", coverage.Ran);
        Assert.Empty(coverage.Unexpected);
        Assert.True(coverage.IsComplete, $"missing: {string.Join(", ", coverage.Missing)}");
        Assert.DoesNotContain("not run", deployment.Title, StringComparison.Ordinal);
        Assert.NotNull(deployment.StepTotals);
        Assert.Equal(0, deployment.StepTotals!.Failed);
        Assert.True(deployment.StepTotals.Passed > 0);
    }

    [Fact]
    public void AFailedDeploymentSeparatesStepsNotReachedFromStepsMissing()
    {
        var failed = TaskDetailsFixtures.WithStatus("details-ui-prod-success.json", "Migrate database", "Failed");
        foreach (var later in new[] { "Record database schema", "Update deployable", "Verify deployable" })
        {
            failed = TaskDetailsFixtures.WithStatus(failed, later, "Skipped", raw: true);
        }
        var result = Translate([
            .. UiProdSteps("Deployments-70", failed),
            TranslationFixtures.Octopus("DeploymentFailed", "Deploy to Prod failed for cmdemo1-ui release 2.4.2909 to Prod", "Deployments-70", "Prod", T0.AddMinutes(9))], Shape());

        var deployment = Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentFailed);
        var coverage = deployment.StepCoverage!;
        Assert.Equal(["Record database schema", "Update deployable", "Verify deployable"], coverage.NotReached);
        Assert.DoesNotContain("Update deployable", coverage.Missing);
        Assert.Equal(1, deployment.StepTotals!.Failed);
        Assert.Contains("Migrate database", deployment.DecidingSteps);
        Assert.Equal(6, deployment.StepTotals.Skipped); // the three not reached and the three revert steps
        Assert.Equal(0, deployment.StepTotals.Canceled);
        Assert.True(deployment.StepTotals.StepSeconds > 0);
    }

    [Fact]
    public void ADeploymentMissingAnExpectedStepNamesItAndAStepNotInTheProcessIsUnexpected()
    {
        var renamed = TaskDetailsFixtures.Read("details-ui-prod-success.json").Replace("Step 6: Seed demo employees", "Step 6: Seed demo data", StringComparison.Ordinal);
        var steps = UiProdSteps("Deployments-71", renamed).Where(s => TaskDetailsFixturesName(s) != "Pin version").ToArray();

        var deployment = Assert.Single(Translate([.. steps, ProdSucceeded("Deployments-71")], Shape()).Events, e => e.Type == DomainEventTypes.DeploymentSucceeded);

        Assert.Equal(["Pin version", "Seed demo employees"], deployment.StepCoverage!.Missing);
        Assert.Equal(["Seed demo data"], deployment.StepCoverage.Unexpected);
        Assert.EndsWith("; expected steps not run: Pin version, Seed demo employees; step not in the pipeline shape: Seed demo data", deployment.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void DeploymentStepKindsComeFromTheShapeAndCarryNumberAndWarning()
    {
        var warned = TaskDetailsFixtures.WithStatus("details-ui-prod-success.json", "Verify deployable", "SuccessWithWarning");
        var result = Translate([.. UiProdSteps("Deployments-72", warned), ProdSucceeded("Deployments-72")], Shape());

        var verify = Assert.Single(result.Events, e => e is { Type: DomainEventTypes.DeploymentStepCompleted, StepName: "Verify deployable" });
        Assert.Equal(DeploymentStepKinds.HealthCheck, verify.StepKind);
        Assert.True(verify.DeploymentMetrics!.Warning);
        Assert.NotNull(verify.DeploymentMetrics.StepNumber);
        Assert.EndsWith("step 'Verify deployable' passed with warnings", verify.Title, StringComparison.Ordinal);
        Assert.Equal(1, Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentSucceeded).StepTotals!.Warnings);
    }

    [Fact]
    public void WithoutAShapeDeploymentsHaveTotalsButNoCoverage()
    {
        var deployment = Assert.Single(Translate([.. UiProdSteps("Deployments-73"), ProdSucceeded("Deployments-73")]).Events, e => e.Type == DomainEventTypes.DeploymentSucceeded);

        Assert.Null(deployment.StepCoverage);
        Assert.NotNull(deployment.StepTotals);
    }

    [Fact]
    public void CoverageIsDeterministicAcrossInputOrder()
    {
        var facts = UiProdSteps("Deployments-74").Append(ProdSucceeded("Deployments-74")).ToArray();

        var older = Shape() with { DiscoveredAt = DateTimeOffset.UnixEpoch.AddDays(-1), Fingerprint = "older" };
        var router = new SystemRouter(new SystemRegistry([PlatformDefinition.Cmdemo1()]));
        TranslationResult Run(IEnumerable<ObservedEvent> f, PipelineShape[] s)
            => DomainTranslator.Translate(f.Select(x => new TranslationInput(x, router.Route(x), ObservedFactKeys.Extract(x))), router.Registry, shapes: s);
        var withBuild = facts.Concat([TranslationFixtures.Job(5101, 120, "Build", "success", T0), TranslationFixtures.Run(120, "success", T0.AddMinutes(4))]).ToArray();

        var forward = Run(withBuild, [Shape(), older]).Events;
        var backward = Run(withBuild.Reverse(), [older, Shape()]).Events;

        Assert.Equal(forward.Select(e => (e.Id, e.Title)), backward.Select(e => (e.Id, e.Title)));
        Assert.Equal(forward.Select(Coverage), backward.Select(Coverage));
        Assert.All(forward.Where(e => e.StepCoverage is not null), e => Assert.Equal(Shape().Fingerprint, e.StepCoverage!.ShapeFingerprint));
        Assert.Contains(forward, e => e is { Type: DomainEventTypes.BuildSucceeded, StepCoverage: not null });
    }

    [Fact]
    public void TheTranslatorVersionIsBumped() => Assert.Equal("1.5.0", TranslationRules.Version);

    [Theory]
    [InlineData("Acceptance Tests [shard 3/6]", "Acceptance Tests")]
    [InlineData("Acceptance Tests (ARM SQLite) [shard 5/6]", "Acceptance Tests (ARM SQLite)")]
    [InlineData("Build", "Build")]
    public void ShardedJobNamesCollapse(string name, string collapsed) => Assert.Equal(collapsed, StepNames.Collapse(name));

    private static string Coverage(DomainEvent e)
        => e.StepCoverage is not { } c ? "" : string.Join("|", c.Expected) + "/" + string.Join("|", c.Ran) + "/" + string.Join("|", c.Missing) + "/"
            + string.Join("|", c.Unexpected) + "/" + string.Join("|", c.NotReached) + "/" + string.Join("|", c.Skipped);

    private static ObservedEvent SignOffRaised(string deploymentId)
        => TranslationFixtures.Octopus("ManualInterventionInterruptionRaised", "Manual intervention required for cmdemo1-ui release 2.4.2909 to Prod", deploymentId, "Prod", T0.AddSeconds(5), extraRelated: ["Interruptions-9"]);

    private static ObservedEvent SignOffSubmitted(string deploymentId)
        => TranslationFixtures.Octopus("Modified", "Interruption submitted for cmdemo1-ui release 2.4.2909 to Prod", deploymentId, "Prod", T0.AddSeconds(49), user: "jeffrey", extraRelated: ["Interruptions-9"], submitted: true);

    [Fact]
    public void AWaitingSignOffIsNotAnUnexpectedStep()
    {
        var result = Translate([SignOffRaised("Deployments-80"), .. UiProdSteps("Deployments-80"), SignOffSubmitted("Deployments-80"), ProdSucceeded("Deployments-80")], Shape());

        var deployment = Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentSucceeded);
        Assert.Empty(deployment.StepCoverage!.Unexpected);
        Assert.True(deployment.StepCoverage.IsComplete, Coverage(deployment));
    }

    [Fact]
    public void SignOffWebhooksAloneDoNotSwitchCoverageOn()
    {
        var result = Translate([SignOffRaised("Deployments-81"), SignOffSubmitted("Deployments-81"), ProdSucceeded("Deployments-81")], Shape());

        var deployment = Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentSucceeded);
        Assert.Null(deployment.StepCoverage);
        Assert.Null(deployment.StepTotals);
        Assert.DoesNotContain("not run", deployment.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void APipelineWithTwoProjectsInTheShapeGetsNoCoverageRatherThanTheWrongProcess()
    {
        var octopus = PipelineFixtures.Octopus();
        var ui = octopus.Projects.Single(p => p.Slug == "cmdemo1-ui");
        var twoProjects = PipelineShape.Create("cmdemo1", DateTimeOffset.UnixEpoch, [], [.. octopus.Projects, ui with { Slug = "cmdemo1-system" }], octopus.Environments);
        var platform = PlatformDefinition.Cmdemo1();
        platform.OctopusProjectPipelines["cmdemo1-system"] = "app-ui";
        var router = new SystemRouter(new SystemRegistry([platform]));
        var facts = UiProdSteps("Deployments-82").Append(ProdSucceeded("Deployments-82"));

        var result = DomainTranslator.Translate(facts.Select(f => new TranslationInput(f, router.Route(f), ObservedFactKeys.Extract(f))), router.Registry, shapes: [twoProjects]);

        Assert.Null(Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentSucceeded).StepCoverage);
    }

    [Fact]
    public void AnAlwaysRunStepAfterAFailureDoesNotTurnNotReachedStepsIntoMissingOnes()
    {
        var failed = TaskDetailsFixtures.WithStatus("details-ui-prod-success.json", "Migrate database", "Failed");
        foreach (var later in new[] { "Seed demo employees", "Record database schema", "Update deployable" })
        {
            failed = TaskDetailsFixtures.WithStatus(failed, later, "Skipped", raw: true);
        }
        // "Verify deployable" still runs, as an always-run step would.
        var result = Translate([
            .. UiProdSteps("Deployments-83", failed),
            TranslationFixtures.Octopus("DeploymentFailed", "Deploy to Prod failed for cmdemo1-ui release 2.4.2909 to Prod", "Deployments-83", "Prod", T0.AddMinutes(9))], Shape());

        var coverage = Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentFailed).StepCoverage!;
        Assert.Equal(["Seed demo employees", "Record database schema", "Update deployable"], coverage.NotReached);
        Assert.Empty(coverage.Missing);
    }

    [Fact]
    public void AStepSkippedByItsConditionOnASuccessfulDeploymentIsSkippedNotMissing()
    {
        var skipped = TaskDetailsFixtures.WithStatus("details-ui-prod-success.json", "Seed demo employees", "Skipped");
        var deployment = Assert.Single(Translate([.. UiProdSteps("Deployments-84", skipped), ProdSucceeded("Deployments-84")], Shape()).Events,
            e => e.Type == DomainEventTypes.DeploymentSucceeded);

        Assert.Equal(["Seed demo employees"], deployment.StepCoverage!.Skipped);
        Assert.True(deployment.StepCoverage.IsComplete);
        Assert.DoesNotContain("Seed demo employees", deployment.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void ARerunOfFailedJobsCountsJobsThatPassedInTheEarlierAttempt()
    {
        var facts = BuildJobs.Select((j, i) => TranslationFixtures.Job(7000 + i, 130, j, j == "Unit tests" ? "failure" : "success", T0.AddMinutes(i)))
            .Append(TranslationFixtures.Run(130, "failure", T0.AddMinutes(9)))
            .Append(Attempt2(TranslationFixtures.Job(7100, 130, "Unit tests", "success", T0.AddHours(1))))
            .Append(Attempt2(TranslationFixtures.Run(130, "success", T0.AddHours(1).AddMinutes(2))));

        var result = Translate(facts, Shape());

        var rerun = Assert.Single(result.Events, e => e.Type == DomainEventTypes.BuildSucceeded);
        Assert.Equal("cmdemo1-workorders:run:130:2", rerun.BuildId);
        Assert.True(rerun.StepCoverage!.IsComplete, Coverage(rerun));
    }

    [Fact]
    public void ACanceledBuildGetsCoverageAndAJobSeenOnlyAsStartedRan()
    {
        var json = """
            {"action":"in_progress","workflow_job":{"id":7201,"run_id":140,"run_attempt":1,"name":"Build","status":"in_progress","conclusion":null,
             "head_sha":"abcdef1234567890","started_at":"2026-11-30T01:20:00Z","completed_at":null,
             "html_url":"https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-workorders/actions/runs/140/job/7201"},
             "repository":{"name":"cmdemo1-workorders","full_name":"clearmeasure-aisf-sample-apps/cmdemo1-workorders"}}
            """;
        var started = GitHubEventNormalizer.NormalizeWebhook("workflow_job", "d-job-7201-started", json, T0);
        started.Id = 987_654;
        var result = Translate([started, TranslationFixtures.Run(140, "cancelled", T0.AddMinutes(4))], Shape());

        var canceled = Assert.Single(result.Events, e => e.Type == DomainEventTypes.BuildCanceled);
        Assert.Contains("Build", canceled.StepCoverage!.Ran);
    }

    [Fact]
    public void JobNamesMatchTheShapeIgnoringCase()
    {
        var facts = BuildJobs.Select((j, i) => TranslationFixtures.Job(7300 + i, 150, j.ToUpperInvariant(), "success", T0.AddMinutes(i))).Append(TranslationFixtures.Run(150, "success", T0.AddMinutes(9)));

        var build = Assert.Single(Translate(facts, Shape()).Events, e => e.Type == DomainEventTypes.BuildSucceeded);

        Assert.True(build.StepCoverage!.IsComplete, Coverage(build));
    }

    [Fact]
    public void ATitleListsAtMostThreeNamesThenHowManyMore()
    {
        var facts = new[] { TranslationFixtures.Job(7400, 160, "Build", "success", T0), TranslationFixtures.Run(160, "success", T0.AddMinutes(4)) };

        var build = Assert.Single(Translate(facts, Shape()).Events, e => e.Type == DomainEventTypes.BuildSucceeded);

        Assert.Equal(4, build.StepCoverage!.Missing.Count);
        Assert.EndsWith("; expected steps not run: Acceptance Tests, Integration Build (SQLite), Security Scan and 1 more", build.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void ARerunCarriesOverJobsSkippedInTheEarlierAttempt()
    {
        var facts = BuildJobs.Select((j, i) => TranslationFixtures.Job(7500 + i, 170, j,
                j == "Unit tests" ? "failure" : j == "Security Scan" ? "skipped" : "success", T0.AddMinutes(i)))
            .Append(TranslationFixtures.Run(170, "failure", T0.AddMinutes(9)))
            .Append(Attempt2(TranslationFixtures.Job(7600, 170, "Unit tests", "success", T0.AddHours(1))))
            .Append(Attempt2(TranslationFixtures.Run(170, "success", T0.AddHours(1).AddMinutes(2))));

        var rerun = Assert.Single(Translate(facts, Shape()).Events, e => e.Type == DomainEventTypes.BuildSucceeded);

        Assert.NotNull(rerun.StepCoverage);
        Assert.Equal(["Security Scan"], rerun.StepCoverage.Skipped);
        Assert.Empty(rerun.StepCoverage.Missing);
    }

    [Fact]
    public void AStepScopedToAnotherEnvironmentThatRanIsUnexpected()
    {
        // "Acceptance tests" is scoped to tdd only; seen running in Prod it is drift.
        var json = TaskDetailsFixtures.Read("details-ui-prod-success.json").Replace("Step 6: Seed demo employees", "Step 6: Acceptance tests", StringComparison.Ordinal);
        var deployment = Assert.Single(Translate([.. UiProdSteps("Deployments-85", json), ProdSucceeded("Deployments-85")], Shape()).Events,
            e => e.Type == DomainEventTypes.DeploymentSucceeded);

        Assert.Equal(["Acceptance tests"], deployment.StepCoverage?.Unexpected);
    }

    private static ObservedEvent Attempt2(ObservedEvent fact)
    {
        fact.PayloadJson = fact.PayloadJson.Replace("\"run_attempt\":1", "\"run_attempt\":2", StringComparison.Ordinal);
        if (fact.SubjectId.EndsWith(":1", StringComparison.Ordinal))
        {
            fact.SubjectId = fact.SubjectId[..^1] + "2";
        }
        fact.IdempotencyKey += ":attempt2";
        fact.EventId += "-a2";
        return fact;
    }

    private static string TaskDetailsFixturesName(ObservedEvent fact) => ObservedFactKeys.Extract(fact).StepName!;
}
