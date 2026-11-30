using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using DigitalTwin.Api.Mcp;
using DigitalTwin.Api.Platform;
using DigitalTwin.Application.Pipelines;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Systems;
using DigitalTwin.GitHub;
using DigitalTwin.Octopus;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>Recorded (secret-free) Octopus and GitHub responses for cmdemo1, captured 2026-11-29.</summary>
internal static class PipelineFixtures
{
    public static string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "pipelines", name));

    public static PipelineShapeFragment Octopus(string? processOverride = null)
        => OctopusShapeParser.Parse(
            Read("projects.json"),
            Read("lifecycles.json"),
            Read("environments.json"),
            new Dictionary<string, string>
            {
                ["deploymentprocess-Projects-981"] = processOverride ?? Read("process-cmdemo1-ui.json"),
                ["deploymentprocess-Projects-1035"] = Read("process-cmdemo1-ui.json")
            },
            ["cmdemo1-ui", "cmdemo1-dashboard"]);

    public static BuildShape Build(string workflow = "Build", params string[] jobs)
        => new("cmdemo1", workflow, $".github/workflows/{workflow.ToLowerInvariant()}.yml", jobs.Length > 0 ? jobs : GitHubShapeParser.Jobs(Read("jobs-build.json")), false);

    public static PipelineShape Shape(PipelineShapeFragment octopus, params BuildShape[] builds)
        => PipelineShape.Create("cmdemo1", DateTimeOffset.UnixEpoch, GitHubShapeParser.MarkIntegrationBuilds(builds.Length > 0 ? builds : [Build()]), octopus.Projects, octopus.Environments);

    /// <summary>The UI project's process with the sign-off step removed.</summary>
    public static string ProcessWithoutSignOff()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(Read("process-cmdemo1-ui.json"))!;
        node["Steps"]!.AsArray().RemoveAt(0);
        return node.ToJsonString();
    }
}

public sealed class PipelineShapeDiscoveryParsingTests
{
    [Fact]
    public void OctopusShapeHasPromotionOrderGatesAndClassifiedSteps()
    {
        var fragment = PipelineFixtures.Octopus();

        Assert.True(fragment.Complete);
        Assert.Equal(["tdd", "uat", "prod"], fragment.Environments);
        var ui = Assert.Single(fragment.Projects, p => p.Slug == "cmdemo1-ui");
        Assert.Equal("cmdemo1-lifecycle", ui.Lifecycle);
        Assert.Equal(["tdd", "uat", "prod"], ui.PromotionOrder);
        Assert.Equal([true, false, false], ui.Phases.Select(p => p.Automatic));
        Assert.Equal(["uat", "prod"], ui.GatedEnvironments);
        var kinds = ui.Steps.ToDictionary(s => s.Name, s => s.Kind);
        Assert.Equal(DeploymentStepKinds.SignOffGate, kinds["Sign-off"]);
        Assert.Equal(DeploymentStepKinds.RestorePoint, kinds["Record restore point"]);
        Assert.Equal(DeploymentStepKinds.SchemaMigration, kinds["Migrate database"]);
        Assert.Equal(DeploymentStepKinds.DeployRevision, kinds["Update deployable"]);
        Assert.Equal(DeploymentStepKinds.HealthCheck, kinds["Verify deployable"]);
        Assert.Equal(DeploymentStepKinds.AcceptanceTests, kinds["Acceptance tests"]);
        Assert.Equal(DeploymentStepKinds.Rollback, kinds["Revert deployable"]);
        Assert.Equal(["prod"], ui.EnvironmentsOf(ui.Steps.Single(s => s.Name == "Record restore point")));
        Assert.Equal(["tdd"], ui.EnvironmentsOf(ui.Steps.Single(s => s.Name == "Acceptance tests")));
    }

    [Fact]
    public void AnUnreadableProcessMakesTheFragmentIncompleteWithANote()
    {
        var fragment = OctopusShapeParser.Parse(
            PipelineFixtures.Read("projects.json"), PipelineFixtures.Read("lifecycles.json"), PipelineFixtures.Read("environments.json"),
            new Dictionary<string, string> { ["deploymentprocess-Projects-981"] = PipelineFixtures.Read("process-cmdemo1-ui.json") },
            ["cmdemo1-ui", "cmdemo1-dashboard"]);

        Assert.False(fragment.Complete);
        Assert.Equal(["Deployment process for cmdemo1-dashboard could not be read"], fragment.Notes);
    }

    [Fact]
    public void OnlyTheSystemsProjectsAreIncludedAndBadJsonIsUnavailable()
    {
        var onlyUi = OctopusShapeParser.Parse(PipelineFixtures.Read("projects.json"), PipelineFixtures.Read("lifecycles.json"), PipelineFixtures.Read("environments.json"),
            new Dictionary<string, string> { ["deploymentprocess-Projects-981"] = PipelineFixtures.Read("process-cmdemo1-ui.json") }, ["cmdemo1-ui"]);
        Assert.Equal(["cmdemo1-ui"], onlyUi.Projects.Select(p => p.Slug));
        Assert.True(onlyUi.Complete);

        var broken = OctopusShapeParser.Parse("{not json", "{}", "{}", new Dictionary<string, string>(), ["cmdemo1-ui"]);
        Assert.False(broken.Complete);
        Assert.StartsWith("Octopus response was not valid JSON", Assert.Single(broken.Notes), StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateEnvironmentOrLifecycleIdsDoNotBreakParsing()
    {
        var environments = """{"Items":[{"Id":"Environments-621","Name":"tdd","SortOrder":1},{"Id":"Environments-621","Name":"tdd","SortOrder":1},{"Id":"Environments-622","Name":"uat","SortOrder":2},{"Id":"Environments-623","Name":"prod","SortOrder":3}]}""";
        var lifecycles = """{"Items":[{"Id":"Lifecycles-675","Name":"Default","Phases":[]},{"Id":"Lifecycles-675","Name":"Default","Phases":[]}]}""";
        var fragment = OctopusShapeParser.Parse(PipelineFixtures.Read("projects.json"), lifecycles, environments,
            new Dictionary<string, string> { ["deploymentprocess-Projects-981"] = """{"Steps":[]}""" }, ["cmdemo1-ui"]);

        Assert.Equal(["tdd", "uat", "prod"], Assert.Single(fragment.Projects).PromotionOrder);
    }

    [Fact]
    public void ALifecycleWithoutPhasesDeploysToEveryEnvironmentByHand()
    {
        var fragment = OctopusShapeParser.Parse(PipelineFixtures.Read("projects.json"), """{"Items":[{"Id":"Lifecycles-675","Name":"Default","Phases":[]}]}""",
            PipelineFixtures.Read("environments.json"), new Dictionary<string, string> { ["deploymentprocess-Projects-981"] = """{"Steps":[]}""" }, ["cmdemo1-ui"]);

        var ui = Assert.Single(fragment.Projects);
        Assert.Equal(["tdd", "uat", "prod"], ui.PromotionOrder);
        Assert.All(ui.Phases, p => Assert.False(p.Automatic));
    }

    [Fact]
    public void GitHubWorkflowsSkipDynamicOnesAndJobsCollapseShards()
    {
        var workflows = GitHubShapeParser.ActiveWorkflows(PipelineFixtures.Read("workflows.json"));
        Assert.Equal(14, workflows.Count);
        Assert.DoesNotContain(workflows, w => w.Path.StartsWith("dynamic/", StringComparison.Ordinal));
        Assert.Equal(46331278724, GitHubShapeParser.LatestRunId(PipelineFixtures.Read("runs-build.json")));
        Assert.Null(GitHubShapeParser.LatestRunId("""{"workflow_runs":[]}"""));

        var jobs = GitHubShapeParser.Jobs(PipelineFixtures.Read("jobs-build.json"));
        Assert.Contains("Acceptance Tests", jobs);
        Assert.Contains("Acceptance Tests (ARM SQLite)", jobs);
        Assert.DoesNotContain(jobs, j => j.Contains("shard", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(13, jobs.Count);
    }

    [Fact]
    public void TheWorkflowRunningIntegrationBuildsIsTheIntegrationBuild()
    {
        var marked = GitHubShapeParser.MarkIntegrationBuilds([
            PipelineFixtures.Build("Architecture", "Architecture tests"),
            PipelineFixtures.Build(),
            PipelineFixtures.Build("Release", "Release")
        ]);

        Assert.Equal(["Build"], marked.Where(b => b.IsIntegrationBuild).Select(b => b.Workflow));
        Assert.Equal(["Architecture"], GitHubShapeParser.MarkIntegrationBuilds([PipelineFixtures.Build("Architecture", "Architecture tests"), PipelineFixtures.Build("Release", "Release")])
            .Where(b => b.IsIntegrationBuild).Select(b => b.Workflow));
    }

    [Theory]
    [InlineData("Approve production", "Octopus.Manual", "Success", DeploymentStepKinds.SignOffGate)]
    [InlineData("Revert pin", "Octopus.Script", "Failure", DeploymentStepKinds.Rollback)]
    [InlineData("Run smoke tests", "Octopus.Script", "Success", DeploymentStepKinds.SmokeTests)]
    [InlineData("Health check", "Octopus.Script", "Success", DeploymentStepKinds.HealthCheck)]
    [InlineData("Deploy new revision", "Octopus.AzurePowerShell", "Success", DeploymentStepKinds.DeployRevision)]
    [InlineData("Pin version", "Octopus.Script", "Success", DeploymentStepKinds.Other)]
    public void DeploymentStepsAreClassified(string name, string actionType, string condition, string expected)
        => Assert.Equal(expected, DeploymentStepKinds.Classify(name, actionType, condition));
}

public sealed class PipelineShapeComparerTests
{
    private static readonly PipelineShape Baseline = PipelineFixtures.Shape(PipelineFixtures.Octopus());

    [Fact]
    public void TheSameInfrastructureHasTheSameFingerprintAndNoDrift()
    {
        var octopus = PipelineFixtures.Octopus();
        var reordered = PipelineShape.Create("cmdemo1", DateTimeOffset.UtcNow,
            GitHubShapeParser.MarkIntegrationBuilds([PipelineFixtures.Build("Build", [.. GitHubShapeParser.Jobs(PipelineFixtures.Read("jobs-build.json")).Reverse()])]),
            octopus.Projects.Reverse(), octopus.Environments);

        Assert.Equal(Baseline.Fingerprint, reordered.Fingerprint);
        Assert.Equal(16, Baseline.Fingerprint.Length);
        Assert.Empty(PipelineShapeComparer.Compare(Baseline, reordered));
    }

    [Fact]
    public void RemovingTheSignOffGateIsHighDriftForEachGatedEnvironment()
    {
        var current = PipelineFixtures.Shape(PipelineFixtures.Octopus(PipelineFixtures.ProcessWithoutSignOff()));

        var drift = PipelineShapeComparer.Compare(Baseline, current);

        Assert.NotEqual(Baseline.Fingerprint, current.Fingerprint);
        Assert.Equal(
            ["cmdemo1-ui: Prod sign-off gate removed (High)", "cmdemo1-ui: UAT sign-off gate removed (High)"],
            drift.Select(d => $"{d.Subject}: {d.Title} ({d.Severity})"));
    }

    [Fact]
    public void SkippingAnEnvironmentAndMakingAPhaseAutomaticAreFound()
    {
        var lifecycle = """
            {"Items":[{"Id":"Lifecycles-675","Name":"cmdemo1-lifecycle","Phases":[
              {"Name":"tdd","AutomaticDeploymentTargets":["Environments-621"],"OptionalDeploymentTargets":[]},
              {"Name":"prod","AutomaticDeploymentTargets":["Environments-623"],"OptionalDeploymentTargets":[]}]}]}
            """;
        var octopus = OctopusShapeParser.Parse(PipelineFixtures.Read("projects.json"), lifecycle, PipelineFixtures.Read("environments.json"),
            new Dictionary<string, string> { ["deploymentprocess-Projects-981"] = PipelineFixtures.Read("process-cmdemo1-ui.json"), ["deploymentprocess-Projects-1035"] = PipelineFixtures.Read("process-cmdemo1-ui.json") },
            ["cmdemo1-ui", "cmdemo1-dashboard"]);

        var drift = PipelineShapeComparer.Compare(Baseline, PipelineFixtures.Shape(octopus)).Where(d => d.Subject == "cmdemo1-ui").ToList();

        Assert.Contains(drift, d => d.Kind == PipelineDriftKinds.EnvironmentSkipped && d.Title == "UAT skipped in promotion order" && d.Severity == PipelineDriftSeverity.High);
        Assert.Contains(drift, d => d.Kind == PipelineDriftKinds.SignOffRemoved && d.Title == "UAT sign-off gate removed");
        Assert.Contains(drift, d => d.Kind == PipelineDriftKinds.PhaseNowAutomatic && d.Title == "Releases now enter Prod automatically" && d.Severity == PipelineDriftSeverity.Medium);
        Assert.Equal(PipelineDriftSeverity.High, drift[0].Severity);
    }

    [Fact]
    public void DeploymentStepChangesAreMediumAndAdditionsInfo()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(PipelineFixtures.Read("process-cmdemo1-ui.json"))!;
        var steps = node["Steps"]!.AsArray();
        steps[3]!["Actions"]![0]!["IsDisabled"] = true;                                 // Migrate database
        steps[10]!["Actions"]![0]!["Environments"] = new System.Text.Json.Nodes.JsonArray(); // Acceptance tests: everywhere
        steps.RemoveAt(8);                                                                // Verify deployable
        steps.Add(System.Text.Json.Nodes.JsonNode.Parse("""{"Name":"Smoke","Condition":"Success","Actions":[{"Name":"Smoke tests","ActionType":"Octopus.Script","Environments":[],"ExcludedEnvironments":[]}]}"""));

        var drift = PipelineShapeComparer.Compare(Baseline, PipelineFixtures.Shape(PipelineFixtures.Octopus(node.ToJsonString())))
            .Select(d => $"{d.Kind}|{d.Title}|{d.Severity}").ToList();

        Assert.Contains("deploymentStepDisabled|Deployment step 'Migrate database' disabled|Medium", drift);
        Assert.Contains("deploymentStepRemoved|Deployment step 'Verify deployable' removed|Medium", drift);
        Assert.Contains("deploymentStepScopeChanged|Deployment step 'Acceptance tests' now runs in TDD, UAT, Prod|Medium", drift);
        Assert.Contains("deploymentStepAdded|Deployment step 'Smoke tests' added|Info", drift);
        Assert.Equal(4, drift.Count);
    }

    [Fact]
    public void BuildStepAndIntegrationBuildChangesAreFound()
    {
        var jobs = GitHubShapeParser.Jobs(PipelineFixtures.Read("jobs-build.json")).Where(j => !j.StartsWith("Integration Build", StringComparison.Ordinal) && j != "Code Analysis").Append("Lint").ToArray();
        var current = PipelineFixtures.Shape(PipelineFixtures.Octopus(), PipelineFixtures.Build("Build", jobs), PipelineFixtures.Build("Nightly", "Integration Build (nightly)"));

        var drift = PipelineShapeComparer.Compare(Baseline, current).Select(d => $"{d.Kind}|{d.Title}").ToList();

        Assert.Contains("buildStepRemoved|Build step 'Code Analysis' removed from 'Build'", drift);
        Assert.Contains("buildStepRemoved|Build step 'Integration Build (SQLite)' removed from 'Build'", drift);
        Assert.Contains("buildStepAdded|Build step 'Lint' added to 'Build'", drift);
        Assert.Contains("integrationBuildChanged|Integration build changed from 'Build' to 'Nightly'", drift);
        Assert.Contains("buildAdded|Build 'Nightly' added", drift);
    }

    [Fact]
    public void AMissingProjectAndBuildAreMedium()
    {
        var current = PipelineShape.Create("cmdemo1", DateTimeOffset.UnixEpoch, [], PipelineFixtures.Octopus().Projects.Where(p => p.Slug == "cmdemo1-ui"), ["tdd", "uat", "prod"]);

        var drift = PipelineShapeComparer.Compare(Baseline, current);

        Assert.Contains(drift, d => d.Kind == PipelineDriftKinds.ProjectMissing && d.Subject == "cmdemo1-dashboard" && d.Severity == PipelineDriftSeverity.Medium);
        Assert.Contains(drift, d => d.Kind == PipelineDriftKinds.BuildMissing && d.Severity == PipelineDriftSeverity.Medium);
        Assert.Contains(drift, d => d.Kind == PipelineDriftKinds.IntegrationBuildChanged && d.Title == "Integration build changed from 'Build' to none");
    }
}

public sealed class PipelineShapeServiceTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-29T18:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly JsonSerializerOptions CandidateJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    internal sealed class FakeSource(string name, Func<PipelineShapeFragment> next) : IPipelineShapeSource
    {
        public Func<PipelineShapeFragment> Next { get; set; } = next;
        public int Calls { get; private set; }
        public string Name => name;

        public Task<PipelineShapeFragment> DiscoverAsync(PlatformDefinition system, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Next());
        }
    }

    internal static FakeSource GitHub(params BuildShape[] builds)
        => new("github", () => new PipelineShapeFragment("github", true, GitHubShapeParser.MarkIntegrationBuilds(builds.Length > 0 ? builds : [PipelineFixtures.Build()]), [], [], []));

    internal static FakeSource Octopus(Func<PipelineShapeFragment>? next = null) => new("octopus", next ?? (() => PipelineFixtures.Octopus()));

    private static PipelineShapeService Service(ManualClock clock, PipelineBaselineCatalog? baselines = null, params IPipelineShapeSource[] sources)
        => new(sources, new SystemRegistry([PlatformDefinition.Cmdemo1()]), baselines ?? new PipelineBaselineCatalog([]), clock, NullLogger<PipelineShapeService>.Instance);

    [Fact]
    public async Task TheFirstCompleteDiscoveryIsAProvisionalBaselineWithNoDrift()
    {
        var clock = new ManualClock(T0);
        using var service = Service(clock, null, GitHub(), Octopus());

        Assert.Null(service.Get("cmdemo1")!.Current);
        await service.DiscoverAsync(null, default);

        var view = service.Get("CMDEMO1")!;
        Assert.NotNull(view.Current);
        Assert.Equal(PipelineShapeService.FirstDiscoveryBaseline, view.Baseline!.Source);
        Assert.Equal(view.Current!.Fingerprint, view.Baseline.Fingerprint);
        Assert.Empty(view.Drift);
        Assert.Empty(view.History);
        Assert.Equal(T0, view.LastAttemptAt);
        var summary = Assert.Single(service.List());
        Assert.Equal(["tdd", "uat", "prod"], summary.Environments);
        Assert.Equal((1, 2, 0), (summary.Builds, summary.Projects, summary.DriftCount));
    }

    [Fact]
    public async Task ARemovedGateShowsAsHighDriftAndAShapeChange()
    {
        var clock = new ManualClock(T0);
        var octopus = Octopus();
        using var service = Service(clock, null, GitHub(), octopus);
        await service.DiscoverAsync(null, default);
        var first = service.Get("cmdemo1")!.Current!.Fingerprint;

        octopus.Next = () => PipelineFixtures.Octopus(PipelineFixtures.ProcessWithoutSignOff());
        clock.Now = T0.AddHours(6);
        await service.DiscoverAsync("cmdemo1", default);

        var view = service.Get("cmdemo1")!;
        Assert.Equal(2, view.Drift.Count(d => d.Kind == PipelineDriftKinds.SignOffRemoved && d.Severity == PipelineDriftSeverity.High));
        var change = Assert.Single(view.History);
        Assert.Equal((T0.AddHours(6), first, view.Current!.Fingerprint), (change.At, change.BeforeFingerprint, change.AfterFingerprint));
        Assert.Equal(2, service.List()[0].HighDriftCount);
    }

    [Fact]
    public async Task AnUnchangedRediscoveryAddsNoHistory()
    {
        var clock = new ManualClock(T0);
        using var service = Service(clock, null, GitHub(), Octopus());
        await service.DiscoverAsync(null, default);
        clock.Now = T0.AddHours(6);
        await service.DiscoverAsync(null, default);

        var view = service.Get("cmdemo1")!;
        Assert.Empty(view.History);
        Assert.Equal(T0.AddHours(6), view.LastAttemptAt);
    }

    [Fact]
    public async Task AnUnavailableSourceKeepsItsPreviousPartInsteadOfLookingRemoved()
    {
        var clock = new ManualClock(T0);
        var octopus = Octopus();
        using var service = Service(clock, null, GitHub(), octopus);
        await service.DiscoverAsync(null, default);
        var fingerprint = service.Get("cmdemo1")!.Current!.Fingerprint;

        octopus.Next = () => PipelineShapeFragment.Unavailable("octopus", "Octopus unavailable: 503");
        await service.DiscoverAsync(null, default);

        var view = service.Get("cmdemo1")!;
        Assert.Equal(fingerprint, view.Current!.Fingerprint);
        Assert.Empty(view.Drift);
        Assert.Equal(["octopus: Octopus unavailable: 503"], view.Notes);
    }

    [Fact]
    public async Task AnIncompleteOctopusReadKeepsItsEnvironmentsWithItsProjects()
    {
        var clock = new ManualClock(T0);
        var octopus = Octopus();
        using var service = Service(clock, null, GitHub(), octopus);
        await service.DiscoverAsync(null, default);
        var fingerprint = service.Get("cmdemo1")!.Current!.Fingerprint;

        octopus.Next = () => PipelineFixtures.Octopus() with { Complete = false, Environments = ["tdd"], Notes = ["process unreadable"] };
        await service.DiscoverAsync(null, default);

        var view = service.Get("cmdemo1")!;
        Assert.Equal(fingerprint, view.Current!.Fingerprint);
        Assert.Equal(["tdd", "uat", "prod"], view.Current.Environments);
        Assert.Empty(view.Drift);
    }

    [Fact]
    public async Task ADiscoveryThatFailsStillCountsAsAnAttemptForBackOff()
    {
        var clock = new ManualClock(T0);
        using var cts = new CancellationTokenSource();
        var octopus = Octopus(() =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        using var service = Service(clock, null, GitHub(), octopus);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DiscoverAsync(null, cts.Token));

        Assert.Null(service.LastDiscoveryAt);
        Assert.Equal(T0, service.LastDiscoveryAttemptAt);
    }

    [Fact]
    public async Task AnIncompleteFirstDiscoveryIsNotTakenAsTheBaseline()
    {
        var clock = new ManualClock(T0);
        var octopus = Octopus(() => PipelineShapeFragment.Unavailable("octopus", "OCTOPUS_API_KEY not configured"));
        using var service = Service(clock, null, GitHub(), octopus);
        await service.DiscoverAsync(null, default);
        Assert.Null(service.Get("cmdemo1")!.Baseline);

        octopus.Next = () => PipelineFixtures.Octopus();
        await service.DiscoverAsync(null, default);
        Assert.Equal(PipelineShapeService.FirstDiscoveryBaseline, service.Get("cmdemo1")!.Baseline!.Source);
        Assert.Empty(service.Get("cmdemo1")!.Drift);
    }

    [Fact]
    public async Task AThrowingSourceBecomesANoteAndTheOthersStillCount()
    {
        var clock = new ManualClock(T0);
        using var service = Service(clock, null, GitHub(), Octopus(() => throw new HttpRequestException("connection refused")));
        await service.DiscoverAsync(null, default);

        var view = service.Get("cmdemo1")!;
        Assert.Single(view.Current!.Builds);
        Assert.Equal(["octopus: octopus failed: connection refused"], view.Notes);
    }

    [Fact]
    public async Task AConfiguredBaselineWinsOverTheFirstDiscovery()
    {
        var clock = new ManualClock(T0);
        var approved = PipelineFixtures.Shape(PipelineFixtures.Octopus());
        var catalog = new PipelineBaselineCatalog([new PipelineBaseline("cmdemo1", "jeffrey", T0.AddDays(-1), approved)]);
        using var service = Service(clock, catalog, GitHub(), Octopus(() => PipelineFixtures.Octopus(PipelineFixtures.ProcessWithoutSignOff())));
        await service.DiscoverAsync(null, default);

        var view = service.Get("cmdemo1")!;
        Assert.Equal((PipelineShapeService.ConfiguredBaseline, "jeffrey"), (view.Baseline!.Source, view.Baseline.ApprovedBy));
        Assert.Contains(view.Drift, d => d.Title == "Prod sign-off gate removed");
    }

    [Fact]
    public async Task HistoryKeepsTheLatestTwentyChanges()
    {
        var clock = new ManualClock(T0);
        var i = 0;
        var github = new FakeSource("github", () => new PipelineShapeFragment("github", true, [PipelineFixtures.Build("Build", $"job {i}")], [], [], []));
        using var service = Service(clock, null, github, Octopus());
        for (; i < 25; i++)
        {
            clock.Now = T0.AddMinutes(i);
            await service.DiscoverAsync(null, default);
        }

        var history = service.Get("cmdemo1")!.History;
        Assert.Equal(PipelineShapeService.HistoryLimit, history.Count);
        Assert.Equal(T0.AddMinutes(24), history[0].At);
        Assert.Equal(T0.AddMinutes(5), history[^1].At);
    }

    [Fact]
    public async Task UnknownSystemsAndUndiscoveredCandidatesAreNull()
    {
        using var service = Service(new ManualClock(T0), null, GitHub(), Octopus());
        Assert.Null(service.Get("nope"));
        Assert.Null(service.BaselineCandidate("cmdemo1"));
        await service.DiscoverAsync("nope", default);
        Assert.Null(service.Get("cmdemo1")!.Current);
    }

    [Fact]
    public async Task TheBaselineCandidateRoundTripsThroughConfiguration()
    {
        using var service = Service(new ManualClock(T0), null, GitHub(), Octopus());
        await service.DiscoverAsync(null, default);
        var candidate = service.BaselineCandidate("cmdemo1")!;
        var json = JsonSerializer.Serialize(new[] { candidate with { ApprovedBy = "jeffrey", ApprovedAt = T0 } }, CandidateJson);

        var registry = new SystemRegistry([PlatformDefinition.Cmdemo1()]);
        var loaded = Assert.Single(PipelineBaselinesConfiguration.Parse(json, registry));

        Assert.Equal(candidate.Shape.Fingerprint, loaded.Shape.Fingerprint);
        Assert.Equal("jeffrey", loaded.ApprovedBy);
        Assert.Empty(PipelineShapeComparer.Compare(loaded.Shape, candidate.Shape));
    }
}

public sealed class PipelineBaselinesConfigurationTests
{
    private static readonly SystemRegistry Registry = new([PlatformDefinition.Cmdemo1()]);

    [Fact]
    public void NoConfigurationMeansNoBaselines()
        => Assert.Empty(PipelineBaselinesConfiguration.Load(new ConfigurationBuilder().Build(), Registry));

    [Fact]
    public void AnUnknownSystemOrMissingFileStopsStartUp()
    {
        var unknown = Assert.Throws<InvalidOperationException>(() => PipelineBaselinesConfiguration.Parse("""[{"systemId":"other","approvedBy":"x","shape":{"systemId":"other","builds":[],"projects":[],"environments":[],"fingerprint":""}}]""", Registry));
        Assert.Contains("other", unknown.Message, StringComparison.Ordinal);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Twin:PipelineBaselines:File"] = "/nope/baselines.json" }).Build();
        Assert.Throws<InvalidOperationException>(() => PipelineBaselinesConfiguration.Load(config, Registry));
    }

    [Fact]
    public void AnEntryWithoutAShapeStopsStartUpWithItsSystemNamed()
    {
        var missing = Assert.Throws<InvalidOperationException>(() => PipelineBaselinesConfiguration.Parse("""[{"systemId":"cmdemo1","approvedBy":"x"}]""", Registry));
        Assert.Contains("no shape: cmdemo1", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AHandEditedFingerprintIsRecomputedFromContent()
    {
        var loaded = Assert.Single(PipelineBaselinesConfiguration.Parse("""
            // committed baseline
            [{"systemId":"cmdemo1","approvedBy":"jeffrey","shape":{"systemId":"cmdemo1","builds":[],"projects":[],"environments":["tdd","uat","prod"],"fingerprint":"edited"}},]
            """, Registry));

        Assert.Equal(PipelineShape.Create("cmdemo1", default, [], [], ["tdd", "uat", "prod"]).Fingerprint, loaded.Shape.Fingerprint);
    }
}

public sealed class PipelineShapeMcpToolTests
{
    [Fact]
    public async Task ToolsAnswerForASystemAndExplainUnknownOnes()
    {
        using var service = new PipelineShapeService(
            [PipelineShapeServiceTests.GitHub(), PipelineShapeServiceTests.Octopus(() => PipelineFixtures.Octopus(PipelineFixtures.ProcessWithoutSignOff()))],
            new SystemRegistry([PlatformDefinition.Cmdemo1()]),
            new PipelineBaselineCatalog([new PipelineBaseline("cmdemo1", "jeffrey", null, PipelineFixtures.Shape(PipelineFixtures.Octopus()))]),
            TimeProvider.System, NullLogger<PipelineShapeService>.Instance);
        await service.DiscoverAsync(null, default);
        var tools = new PipelineShapeMcpTools(service);

        using var drift = JsonDocument.Parse(tools.GetPipelineDrift("cmdemo1"));
        Assert.Contains(drift.RootElement.GetProperty("drift").EnumerateArray(), d => d.GetProperty("title").GetString() == "Prod sign-off gate removed" && d.GetProperty("severity").GetString() == "High");
        using var all = JsonDocument.Parse(tools.GetPipelineShape());
        Assert.Equal(1, all.RootElement.GetArrayLength());
        using var one = JsonDocument.Parse(tools.GetPipelineShape("cmdemo1"));
        Assert.Equal("configured", one.RootElement.GetProperty("baseline").GetProperty("source").GetString());
        Assert.Contains("list_systems", tools.GetPipelineDrift("nope"), StringComparison.Ordinal);
    }
}

[Collection(SqlServerTests.Name)]
public sealed class PipelineShapeApiTests(SqlServerFixture sql)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ShapesDriftAndTheCandidateAreServedAndProtected()
    {
        var octopus = PipelineShapeServiceTests.Octopus();
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), null, services =>
        {
            services.RemoveAll<IPipelineShapeSource>();
            services.AddSingleton<IPipelineShapeSource>(PipelineShapeServiceTests.GitHub());
            services.AddSingleton<IPipelineShapeSource>(octopus);
        });
        using var anonymous = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/pipeline-shapes")).StatusCode);

        using var client = app.CreateAuthedClient();
        var system = PlatformDefinition.Default.SystemSlug;
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/pipeline-shapes/{system}/baseline-candidate")).StatusCode);

        var discovered = await (await client.PostAsync("/api/admin/pipeline-shapes/discover", null)).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(2, discovered[0].GetProperty("projects").GetInt32());

        octopus.Next = () => PipelineFixtures.Octopus(PipelineFixtures.ProcessWithoutSignOff());
        await client.PostAsync($"/api/admin/pipeline-shapes/discover?system={system}", null);

        var view = await client.GetFromJsonAsync<JsonElement>($"/api/pipeline-shapes/{system}", Json);
        Assert.Contains(view.GetProperty("drift").EnumerateArray(), d => d.GetProperty("title").GetString() == "UAT sign-off gate removed");
        Assert.Equal(1, view.GetProperty("history").GetArrayLength());
        var candidate = await client.GetFromJsonAsync<JsonElement>($"/api/pipeline-shapes/{system}/baseline-candidate", Json);
        Assert.Equal(view.GetProperty("current").GetProperty("fingerprint").GetString(), candidate.GetProperty("shape").GetProperty("fingerprint").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/pipeline-shapes/nope")).StatusCode);
    }
}
