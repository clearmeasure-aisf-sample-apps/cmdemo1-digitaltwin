using System.Globalization;
using System.Text.Json;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Normalization;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Systems;
using DigitalTwin.Core.Translation;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#83: build steps report their numbers through the build-step metrics convention (docs/build-step-metrics.md).</summary>
public sealed class BuildStepMetricsTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-29T10:00:00Z", CultureInfo.InvariantCulture);
    private const string Org = "clearmeasure-aisf-sample-apps";

    // ---------------- Acceptance criteria ----------------

    [Fact]
    public void TestCountsPerBuildUnitTestStepShowsPassedAndFailedAndBuildFailedNamesIt()
    {
        var result = TranslationFixtures.Translate(
            TranslationFixtures.Job(5001, 102, "Integration Build (SQL container)", "failure", T0),
            Check(9001, "unit-tests", "failure", Report("unit-tests", "tests", 102, """ "suite":"unit","tests":{"passed":1198,"failed":2,"skipped":0} """), T0.AddMinutes(1)),
            Check(9002, "warnings", "success", Report("warnings", "warnings", 102, """ "warnings":{"count":0,"warningsAsErrors":true} """), T0.AddMinutes(1)),
            TranslationFixtures.Run(102, "failure", T0.AddMinutes(4)));

        var step = Assert.Single(result.Events, e => e.StepName == "unit-tests");
        Assert.Equal(DomainEventTypes.BuildStepCompleted, step.Type);
        Assert.Equal(StepKinds.UnitTests, step.StepKind);
        Assert.Equal(StepOutcomes.Failed, step.Outcome);
        Assert.Equal(new TestCounts(1198, 2, 0), step.Metrics!.Tests);
        Assert.Equal("cmdemo1-workorders:run:102:1", step.BuildId);
        Assert.Equal("Work Orders UI build step 'unit-tests' failed: 1,198 passed, 2 failed, 0 skipped", step.Title);

        var failed = Assert.Single(result.Events, e => e.Type == DomainEventTypes.BuildFailed);
        Assert.Contains("unit-tests", failed.DecidingSteps);
        Assert.Contains("unit-tests", failed.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("warnings", failed.DecidingSteps);
    }

    [Fact]
    public void CoverageAgainstItsBaselineShowsBothAndFails()
    {
        var result = TranslationFixtures.Translate(
            Check(9003, "coverage", "failure", Report("coverage", "coverage", 103, """ "coverage":{"linePercent":79,"baselinePercent":81} """), T0));

        var step = Assert.Single(result.Events);
        Assert.Equal(StepKinds.CoverageRatchet, step.StepKind);
        Assert.Equal(StepOutcomes.Failed, step.Outcome);
        Assert.Equal(new CoverageMeasure(79, 81), step.Metrics!.Coverage);
        Assert.EndsWith("failed: 79.0% line coverage against a 81.0% baseline", step.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void WarningsAndArchitectureViolationsAreShownOnTheirSteps()
    {
        var result = TranslationFixtures.Translate(
            Check(9004, "warnings", "success", Report("warnings", "warnings", 104, """ "warnings":{"count":3} """), T0),
            Check(9005, "architecture", "success", Report("architecture", "architecture", 104, """ "architecture":{"violations":0,"rules":42} """), T0));

        var warnings = Assert.Single(result.Events, e => e.StepName == "warnings");
        Assert.Equal(StepKinds.Compile, warnings.StepKind);
        Assert.Equal(new WarningCounts(3, false), warnings.Metrics!.Warnings);
        Assert.EndsWith("3 warnings", warnings.Title, StringComparison.Ordinal);
        var architecture = Assert.Single(result.Events, e => e.StepName == "architecture");
        Assert.Equal(StepKinds.ArchitectureRules, architecture.StepKind);
        Assert.Equal(new ArchitectureRuleCounts(0, 42), architecture.Metrics!.Architecture);
        Assert.EndsWith("0 architecture rule violations across 42 rule checks", architecture.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void AnyRepositoryFollowingTheConventionInAnotherSystemNeedsNoTwinCode()
    {
        var contoso = PlatformDefinitionTests.Contoso();
        var router = new SystemRouter(new SystemRegistry([PlatformDefinition.Cmdemo1(), contoso]));
        var fact = Check(9006, "security-scan", "success",
            Report("security-scan", "findings", 7, """ "findings":{"category":"security","tool":"CodeQL","critical":0,"high":0,"medium":1,"low":2} """),
            T0, repo: "contoso-storefront", org: "contoso-retail");

        var result = DomainTranslator.Translate([new TranslationInput(fact, router.Route(fact), ObservedFactKeys.Extract(fact))], router.Registry);

        var step = Assert.Single(result.Events);
        Assert.Equal(contoso.SystemSlug, step.SystemId);
        Assert.Equal(StepKinds.SecurityScan, step.StepKind);
        Assert.Equal(new FindingCounts("security", "CodeQL", 0, 0, 1, 2), step.Metrics!.Findings);
        Assert.EndsWith("CodeQL: 0 critical, 0 high, 1 medium, 2 low", step.Title, StringComparison.Ordinal);
        Assert.Equal("contoso-storefront:run:7:1", step.BuildId);
    }

    // ---------------- Normalizer and translation ----------------

    [Fact]
    public void MetricsCheckIsANeutralFactKeyedByRunAndStep()
    {
        var fact = Check(9007, "unit-tests", "success", Report("unit-tests", "tests", 55, """ "suite":"unit","runAttempt":2,"tests":{"passed":5,"failed":0} """), T0);

        Assert.Equal(GitHubEventNormalizer.BuildMetricsEventType, fact.EventType);
        Assert.Equal(GitHubEventNormalizer.BuildMetricsSubjectType, fact.SubjectType);
        Assert.Equal("cmdemo1-workorders:metrics:55:2:unit-tests", fact.SubjectId);
        Assert.Equal(EventOutcome.Success, fact.Outcome);
        Assert.Equal("sha:abcdef1234567890", fact.ChainId);
        var keys = ObservedFactKeys.Extract(fact);
        Assert.Equal((55L, 2, "unit-tests", "main"), (keys.RunId!.Value, keys.RunAttempt!.Value, keys.StepName!, keys.Branch!));
        Assert.Equal(new TestCounts(5, 0, 0), keys.Metrics!.Tests);
    }

    [Fact]
    public void CreatedAndCompletedDeliveriesOfOneCheckAreOneStep()
    {
        var report = Report("unit-tests", "tests", 60, """ "suite":"unit","tests":{"passed":5,"failed":0} """);
        var result = TranslationFixtures.Translate(
            Check(9008, "unit-tests", "success", report, T0, action: "created"),
            Check(9008, "unit-tests", "success", report, T0, action: "completed"));

        var step = Assert.Single(result.Events);
        Assert.Equal(2, step.EvidenceEventIds.Count);
        Assert.Contains(result.Dispositions, d => d.Outcome == TranslationOutcome.Correlated);
    }

    [Fact]
    public void ACompletedCheckWithoutAConclusionIsIgnoredWithAReason()
    {
        var result = TranslationFixtures.Translate(
            Check(9014, "unit-tests", "stale", Report("unit-tests", "tests", 64, """ "suite":"unit","tests":{"passed":1,"failed":0} """), T0));

        Assert.Empty(result.Events);
        var disposition = Assert.Single(result.Dispositions);
        Assert.Equal(TranslationOutcome.Ignored, disposition.Outcome);
        Assert.StartsWith("Metrics check without a conclusion", disposition.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("neutral", StepOutcomes.Passed)]
    [InlineData("timed_out", StepOutcomes.Failed)]
    [InlineData("action_required", StepOutcomes.Failed)]
    [InlineData("cancelled", StepOutcomes.Canceled)]
    [InlineData("skipped", StepOutcomes.Skipped)]
    public void CheckConclusionIsTheStepOutcome(string conclusion, string outcome)
    {
        var result = TranslationFixtures.Translate(
            Check(9009, "unit-tests", conclusion, Report("unit-tests", "tests", 61, """ "suite":"unit","tests":{"passed":1,"failed":0} """), T0));

        Assert.Equal(outcome, Assert.Single(result.Events).Outcome);
    }

    [Fact]
    public void ACheckWithoutTheBlockOrStillRunningStaysAnIgnoredCheck()
    {
        var plain = GitHubEventNormalizer.NormalizeWebhook("check_run", "d-plain", CheckJson(9010, "Linux CI Test Results", "success", "1200 passed", T0), T0);
        var running = GitHubEventNormalizer.NormalizeWebhook("check_run", "d-running",
            CheckJson(9011, "unit-tests", null, Report("unit-tests", "tests", 62, """ "suite":"unit","tests":{"passed":1,"failed":0} """), T0, status: "in_progress", action: "created"), T0);

        Assert.Equal("dev.cdevents.build.finished", plain.EventType);
        Assert.Equal("dev.cdevents.build.created", running.EventType);
        var result = TranslationFixtures.Translate(plain, running);
        Assert.Empty(result.Events);
        Assert.All(result.Dispositions, d => Assert.Equal(TranslationOutcome.Ignored, d.Outcome));
    }

    [Fact]
    public void AReportWithoutARunIsStillAStepWithNoBuild()
    {
        var result = TranslationFixtures.Translate(
            Check(9012, "warnings", "success", BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"warnings\",\"kind\":\"warnings\",\"warnings\":{\"count\":0}}\n```", T0));

        var step = Assert.Single(result.Events);
        Assert.Null(step.BuildId);
        Assert.Equal("warnings", step.StepName);
    }

    [Fact]
    public void MetricsSurviveTheDomainEventJson()
    {
        var result = TranslationFixtures.Translate(
            Check(9013, "unit-tests", "failure", Report("unit-tests", "tests", 63, """ "suite":"unit","tests":{"passed":1198,"failed":2} """), T0));

        var json = JsonSerializer.Serialize(Assert.Single(result.Events), WebJson);
        using var doc = JsonDocument.Parse(json);
        var tests = doc.RootElement.GetProperty("metrics").GetProperty("tests");
        Assert.Equal(1198, tests.GetProperty("passed").GetInt64());
        Assert.Equal(2, tests.GetProperty("failed").GetInt64());
    }

    // ---------------- Convention parser ----------------

    [Fact]
    public void TheReferencePublishersOutputParses()
    {
        // Verbatim output of scripts/ci/build_metrics.py (its own tests pin this format).
        var tests = BuildMetricsConvention.TryParse("<!-- twin-build-metrics/v1 -->\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"unit-tests\",\"kind\":\"tests\",\"runId\":42,\"runAttempt\":1,\"suite\":\"unit\",\"tests\":{\"passed\":52,\"failed\":0,\"skipped\":0}}\n```\n");
        var coverage = BuildMetricsConvention.TryParse("<!-- twin-build-metrics/v1 -->\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"coverage\",\"kind\":\"coverage\",\"runId\":42,\"runAttempt\":1,\"coverage\":{\"linePercent\":88.0,\"baselinePercent\":null}}\n```\n");

        Assert.Equal(new BuildMetricsConvention.Report("unit-tests", 42, 1, new BuildStepMetrics { Kind = "tests", Suite = "unit", Tests = new TestCounts(52, 0, 0) }), tests);
        Assert.Equal(new CoverageMeasure(88, null), coverage!.Metrics.Coverage);
    }


    [Theory]
    [InlineData("no marker at all")]
    [InlineData(BuildMetricsConvention.Marker + " but no block")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{not json}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\"\n")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n[1,2]\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v2\",\"step\":\"s\",\"kind\":\"warnings\",\"warnings\":{\"count\":0}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"\",\"kind\":\"warnings\",\"warnings\":{\"count\":0}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"a\\nb\",\"kind\":\"warnings\",\"warnings\":{\"count\":0}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"s\",\"kind\":\"vibes\"}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"check_run:5\",\"kind\":\"warnings\",\"warnings\":{\"count\":0}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"-flag\",\"kind\":\"warnings\",\"warnings\":{\"count\":0}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"s\",\"kind\":\"warnings\",\"warnings\":{\"count\":-1}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"s\",\"kind\":\"warnings\",\"warnings\":{\"count\":1.5}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"s\",\"kind\":\"tests\",\"suite\":\"smoke\",\"tests\":{\"passed\":1,\"failed\":0}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"s\",\"kind\":\"tests\",\"suite\":\"unit\",\"tests\":{\"passed\":1}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"s\",\"kind\":\"coverage\",\"coverage\":{\"linePercent\":101}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"s\",\"kind\":\"coverage\",\"coverage\":{\"linePercent\":80,\"baselinePercent\":\"81\"}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"s\",\"kind\":\"findings\",\"findings\":{\"category\":\"vibes\",\"critical\":0,\"high\":0,\"medium\":0,\"low\":0}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"s\",\"kind\":\"findings\",\"findings\":{\"category\":\"security\",\"critical\":0,\"high\":0,\"medium\":0}}\n```")]
    [InlineData(BuildMetricsConvention.Marker + "\n```json\n{\"schema\":\"twin-build-metrics/v1\",\"step\":\"s\",\"kind\":\"architecture\",\"architecture\":{}}\n```")]
    public void MalformedOrForeignBlocksAreNotReports(string summary)
        => Assert.Null(BuildMetricsConvention.TryParse(summary));

    [Fact]
    public void OversizedBlocksAndOverlongStepNamesAreNotReports()
    {
        var padding = new string(' ', BuildMetricsConvention.MaxBlockChars + 1);
        Assert.Null(BuildMetricsConvention.TryParse(Report("s", "warnings", 1, " \"warnings\":{\"count\":0}," + JsonSerializer.Serialize("pad") + ":\"" + padding + "\" ")));
        var longStep = new string('s', BuildMetricsConvention.MaxStepChars + 1);
        Assert.Null(BuildMetricsConvention.TryParse(Report(longStep, "warnings", 1, """ "warnings":{"count":0} """)));
    }

    [Fact]
    public void TextAroundTheBlockAndOddRunValuesAreTolerated()
    {
        var summary = "## Unit tests\n\nHuman text first.\n\n" + Report("unit-tests", "tests", -4, """ "suite":"unit","runAttempt":0,"tests":{"passed":3,"failed":1,"skipped":2} """) + "\n\nMore text ``` after.";
        var report = BuildMetricsConvention.TryParse(summary);

        Assert.NotNull(report);
        Assert.Null(report.RunId);
        Assert.Null(report.RunAttempt);
        Assert.Equal(new TestCounts(3, 1, 2), report.Metrics.Tests);
    }

    [Fact]
    public void ToolNamesAreBoundedAndControlFreeAndPercentagesRounded()
    {
        var tool = BuildMetricsConvention.TryParse(Report("scan", "findings", 1,
            """ "findings":{"category":"static-analysis","tool":"Qodana\u0007","critical":0,"high":1,"medium":2,"low":3} """));
        Assert.NotNull(tool);
        Assert.Null(tool.Metrics.Findings!.Tool);
        Assert.Equal(StepKinds.StaticAnalysis, tool.Metrics.StepKind);

        var coverage = BuildMetricsConvention.TryParse(Report("coverage", "coverage", 1, """ "coverage":{"linePercent":79.123456,"baselinePercent":null} """));
        Assert.Equal(new CoverageMeasure(79.12, null), coverage!.Metrics.Coverage);
        Assert.EndsWith("(no baseline)", coverage.Metrics.Describe(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unit", StepKinds.UnitTests)]
    [InlineData("integration", StepKinds.IntegrationTests)]
    [InlineData("acceptance", StepKinds.AcceptanceTests)]
    public void TestSuitesMapToTheirStepKinds(string suite, string kind)
    {
        var report = BuildMetricsConvention.TryParse(Report("t", "tests", 1, $$""" "suite":"{{suite}}","tests":{"passed":1,"failed":0} """));
        Assert.Equal(kind, report!.Metrics.StepKind);
    }

    // ---------------- Fixtures ----------------

    private static int _sequence = 700_000;
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    /// <summary>A convention block with the given step, kind, run and kind-specific members.</summary>
    internal static string Report(string step, string kind, long runId, string members)
        => BuildMetricsConvention.Marker + "\n```json\n"
            + $$"""{"schema":"twin-build-metrics/v1","step":{{JsonSerializer.Serialize(step)}},"kind":"{{kind}}","runId":{{runId}},{{members.Trim()}}}"""
            + "\n```\n";

    internal static ObservedEvent Check(long id, string step, string conclusion, string summary, DateTimeOffset completed,
        string repo = "cmdemo1-workorders", string org = Org, string action = "completed")
    {
        var fact = GitHubEventNormalizer.NormalizeWebhook("check_run", $"d-check-{id}-{action}", CheckJson(id, $"metrics / {step}", conclusion, summary, completed, repo, org, action: action), completed);
        fact.Id = Interlocked.Increment(ref _sequence);
        return fact;
    }

    private static string CheckJson(long id, string name, string? conclusion, string summary, DateTimeOffset completed,
        string repo = "cmdemo1-workorders", string org = Org, string status = "completed", string action = "completed")
        => JsonSerializer.Serialize(new
        {
            action,
            check_run = new
            {
                id,
                name,
                status,
                conclusion,
                head_sha = "abcdef1234567890",
                started_at = completed.AddSeconds(-30).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                completed_at = completed.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                html_url = $"https://github.com/{org}/{repo}/runs/{id}",
                output = new { title = name, summary },
                check_suite = new { head_branch = "main" }
            },
            repository = new { name = repo, full_name = $"{org}/{repo}" },
            sender = new { login = "github-actions[bot]" }
        });
}
