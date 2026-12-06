using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Projections;
using DigitalTwin.Persistence;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;
using Xunit;
using F = DigitalTwin.Tests.Infrastructure.TwinStateFixtures;

namespace DigitalTwin.Tests;

/// <summary>The twin's own pipeline as code: the Octopus definitions, their step bootstraps and the shared deploy scripts agree.</summary>
public sealed partial class ReleasePipelineTests
{
    [Fact]
    public void DeploymentsOfTheTwinsOwnOctopusProjectAreAttributedToTheObserverNotTheSystem()
    {
        Assert.Equal("twin-observer", PlatformDefinition.Cmdemo1().ResolvePipelineIdFromOctopusProject("cmdemo1-digitaltwin"));
        Assert.Null(PlatformDefinition.Cmdemo1().ResolveDeployableFromOctopusProject("cmdemo1-digitaltwin"));
    }

    [Fact]
    public void TheOctopusProcessBelongsToTheSystemAndTheVariablesItReadsStayHere()
    {
        // Pipeline standard step 10: cmdemo1-system octopus/twin.tf owns the project and its process (steps in its
        // octopus/twin/*.sh); this module forgets them without deleting anything and keeps the project's variables.
        var root = RepoRoot();
        var terraform = Path.Combine(root, "deploy", "octopus", "terraform");
        var main = File.ReadAllText(Path.Combine(terraform, "main.tf"));
        var process = File.ReadAllText(Path.Combine(terraform, "process.tf"));

        Assert.DoesNotContain("resource \"octopusdeploy_project\"", main, StringComparison.Ordinal);
        Assert.DoesNotContain("resource \"octopusdeploy_process", process, StringComparison.Ordinal);
        foreach (var forgotten in new[] { "octopusdeploy_process.twin", "octopusdeploy_process_step.twin", "octopusdeploy_process_steps_order.twin" })
        {
            Assert.Matches($"removed \\{{\\s*from = {Regex.Escape(forgotten)}\\s*lifecycle \\{{\\s*destroy = false", process);
        }
        Assert.Matches("removed \\{\\s*from = octopusdeploy_project\\.twin\\s*lifecycle \\{\\s*destroy = false", main);
        Assert.False(Directory.Exists(Path.Combine(terraform, "steps")), "the step scripts live in cmdemo1-system octopus/twin/");

        // The variables the system's step scripts read (get_octopusvariable) are still defined here.
        var defined = QuotedKey().Matches(main).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        string[] read =
        [
            "Azure.ClientId", "Azure.ClientSecret", "Azure.TenantId", "Azure.SubscriptionId", "Twin.OctopusUrl", "Twin.OctopusApiKey",
            "Twin.GitHubPat", "Twin.WebhookSecret", "Twin.ApiKey", "Twin.ResourceGroup", "Twin.AppName", "Twin.AcrName", "Twin.Image",
            "Twin.SystemSlug", "Twin.IntakeTransport", "Twin.PlatformFile", "Twin.RolloutEnvironment", "Twin.EnableEventGrid", "Twin.GitHubOrg",
            "Twin.OctopusSpace",
        ];
        foreach (var variable in read)
        {
            Assert.True(defined.Contains(variable), $"main.tf no longer defines {variable}, which the system's twin steps read");
        }

        // The packaged scripts those steps run are in the package.
        var packager = File.ReadAllText(Path.Combine(root, "deploy", "scripts", "package-twin.sh"));
        foreach (var script in new[] { "deploy/scripts/azure-login.sh", "deploy/scripts/deploy-twin.sh", "deploy/scripts/verify-twin.sh", "deploy/scripts/replay-check.sh", "deploy/scripts/twin-env-secrets.sh", "scripts/register-hooks.sh" })
        {
            Assert.True(File.Exists(Path.Combine(root, script)), $"{script} is not in the repository");
        }
        Assert.Contains("deploy/scripts/*.sh", packager, StringComparison.Ordinal);
        Assert.Contains("scripts/register-hooks.sh", packager, StringComparison.Ordinal);
    }

    [Fact]
    public void TheGitHubDeployAndTheOctopusStepsRunTheSameScripts()
    {
        var workflow = File.ReadAllText(Path.Combine(RepoRoot(), ".github", "workflows", "ci-deploy.yml"));
        Assert.Contains("bash deploy/scripts/deploy-twin.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("bash deploy/scripts/verify-twin.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("bash deploy/scripts/package-twin.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("bash deploy/scripts/octopus-release.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("vars.TWIN_OCTOPUS_RELEASES != 'false'", workflow, StringComparison.Ordinal);
        Assert.Contains("vars.TWIN_DEPLOY_VIA_OCTOPUS == 'false'", workflow, StringComparison.Ordinal);
    }

    [Fact]
    public void TheReplayCheckForcesOneSemanticRebuildAndStillRequiresAnIdenticalSecondPass()
    {
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "scripts", "replay-check.sh"));
        Assert.Contains("/api/admin/rebuild/semantics", script, StringComparison.Ordinal);
        Assert.Contains("FORCE_QUERY=\"&force=true\"", script, StringComparison.Ordinal);
        Assert.Contains(".lastReport.identical == true", script, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryEnvironmentRunsTheBoundedReplayCheckAfterOneSemanticRebuildWhenLegacyRowsRemain()
    {
        // ADR-057/058: tdd, uat and prod gate on the bounded check; a full double rebuild is an operator run (REPLAY_MODE=full).
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "scripts", "replay-check.sh"));
        Assert.Contains("REPLAY_MODE=\"${REPLAY_MODE:-bounded}\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("echo full || echo bounded", script, StringComparison.Ordinal);
        var bounded = script.IndexOf("if [ \"$REPLAY_MODE\" = \"bounded\" ]", StringComparison.Ordinal);
        var semantic = script.IndexOf("one forced semantic rebuild", bounded, StringComparison.Ordinal);
        var sampled = script.IndexOf("/api/admin/replay-check?window=", bounded, StringComparison.Ordinal);
        var exit = script.IndexOf("exit 0", bounded, StringComparison.Ordinal);
        var full = script.IndexOf("rebuild from raw events twice\"", StringComparison.Ordinal);
        Assert.True(bounded > 0 && bounded < semantic && semantic < sampled && sampled < exit && exit < full);
        Assert.Contains("'.passed == true'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTwinDatabasesAreOnlyEverDeployedOnBasic()
    {
        // Decided Nov 22, 2026: the twin databases stay on Basic. The template sets nothing else, and the deploy never keeps
        // or passes another tier (it only leaves an off-Basic prod database untouched, with a warning).
        var bicep = File.ReadAllText(Path.Combine(RepoRoot(), "infra", "main.bicep"));
        var deploy = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "scripts", "deploy-twin.sh"));
        Assert.DoesNotContain("sqlSkuName", bicep, StringComparison.Ordinal);
        Assert.DoesNotContain("'S0'", bicep, StringComparison.Ordinal);
        Assert.Contains("name: 'Basic'", bicep, StringComparison.Ordinal);
        Assert.DoesNotContain("sqlSkuName", deploy, StringComparison.Ordinal);
        Assert.DoesNotContain("sqlMaxSizeBytes", deploy, StringComparison.Ordinal);
        Assert.Contains("manageSqlDatabaseTier = { value: false }", deploy, StringComparison.Ordinal);
    }

    [Fact]
    public void TheJournalFingerprintIndexCoversEveryColumnTheReplayCheckReads()
    {
        var ddl = TwinDbContext.FingerprintIndexDdl("shadow");
        foreach (var column in new[] { "OccurredAt", "EventType", "SubjectType", "SubjectId", "IdempotencyKey", "ChainId", "Outcome" })
        {
            Assert.Contains("[" + column + "]", ddl, StringComparison.Ordinal);
        }
        Assert.Contains("[shadow].[ObservedEvents]", ddl, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "cmdemo1-digitaltwin.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }

    [GeneratedRegex("\"((?:Azure|Twin)\\.[A-Za-z]+)\"")]
    private static partial Regex QuotedKey();



}

[Collection(SqlServerTests.Name)]
public sealed class TwinOwnDeploymentTests(SqlServerFixture sql)
{
    [Fact]
    public async Task TheTwinsOwnOctopusDeploymentsAreNotCountedAsPlatformDeployments()
    {
        var clock = new ManualClock(F.T0.AddHours(3));
        await using var app = new TwinAppFactory(await sql.CreateDatabaseAsync(), configureServices: s => s.AddSingleton<TimeProvider>(clock));
        using var client = app.CreateAuthedClient();
        var state = app.Services.GetRequiredService<StateObservationPublisher>();
        var twinDelivery = F.Delivery("prod", "succeeded", 70, 72);
        twinDelivery.DeploymentId = "Deployments-twin";
        twinDelivery.PipelineId = "twin-observer";
        twinDelivery.DeployableName = null;
        twinDelivery.ProjectSlug = "cmdemo1-digitaltwin";
        await app.Services.TrackActivity().Timeout(TimeSpan.FromSeconds(60)).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
            state.PublishAsync(StateKinds.Delivery, [F.Delivery("prod", "succeeded", 90, 95), twinDelivery], EventSourceKind.Octopus, default)));

        var metrics = await client.GetFromJsonAsync<JsonElement>("/api/metrics?windowDays=7&stage=prod");
        Assert.Equal(1, metrics.GetProperty("totalDeployments").GetInt32());
        var deployments = await client.GetFromJsonAsync<List<JsonElement>>("/api/deployments?stage=prod");
        Assert.Equal(2, deployments!.Count);
    }
}
