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
    public void TheFirstUseSecretMessageGoesToStdoutNotStderr()
    {
        // Octopus logs a script's stderr at Error level, which ends the step SuccessWithWarning and makes the promoter
        // hold the release as "Deployment or health failed" (digitaltwin 1.0.360, staging, Dec 9 2026).
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "scripts", "twin-env-secrets.sh"));
        var line = script.Split('\n').Single(l => l.Contains("Generated Key Vault secret", StringComparison.Ordinal));
        Assert.DoesNotContain(">&2", line, StringComparison.Ordinal);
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
    public void NoDeployStepEverStartsARebuild()
    {
        // ADR-064: the deploy, verify and revert steps run deploy-twin.sh, verify-twin.sh and replay-check.sh. None of them
        // starts a rebuild, and the GitHub deploy has no opt-in rebuild either.
        var root = RepoRoot();
        foreach (var path in new[] { "deploy/scripts/deploy-twin.sh", "deploy/scripts/verify-twin.sh", "deploy/scripts/replay-check.sh", ".github/workflows/ci-deploy.yml" })
        {
            var text = File.ReadAllText(Path.Combine(root, path));
            Assert.DoesNotMatch(@"-X POST[^\n]*/api/admin/rebuild(\?|"")", text);
            Assert.DoesNotContain("force=true", text, StringComparison.Ordinal);
            Assert.DoesNotContain("verify_rebuild", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ADeployOrRevertCancelsARunningRebuildAndProceeds()
    {
        // ADR-064: a deploy (and so a revert, which is a deploy of the previous release) is never blocked by a rebuild.
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "scripts", "deploy-twin.sh"));
        var probe = script.IndexOf("/api/admin/rebuild/status", StringComparison.Ordinal);
        var cancel = script.IndexOf("-X POST -H \"X-Twin-Key: ${TWIN_API_KEY}\" \"https://${FQDN}/api/admin/rebuild/cancel\"", StringComparison.Ordinal);
        var bicep = script.IndexOf("az deployment group create", StringComparison.Ordinal);
        Assert.True(probe > 0 && probe < cancel && cancel < bicep, "the deploy probes, cancels a running rebuild, then deploys");
        Assert.Contains("REBUILD_CANCEL_WAIT_SECONDS:-300", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Deferring", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"Rebuild still running[^\n]*exit 1", script);
    }

    [Fact]
    public void EveryEnvironmentGatesOnTheBoundedReplayCheckOnly()
    {
        // ADR-057/058/064: tdd, uat and prod gate on the bounded check. Rows from before ADR-055 are reported with a pointer to
        // the maintenance job, and REPLAY_MODE=full is refused here.
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "scripts", "replay-check.sh"));
        var refuse = script.IndexOf("is not run in a deploy (ADR-064)", StringComparison.Ordinal);
        var legacy = script.IndexOf("/api/admin/rebuild/semantics", StringComparison.Ordinal);
        var sampled = script.IndexOf("/api/admin/replay-check?window=", StringComparison.Ordinal);
        Assert.True(refuse > 0 && refuse < legacy && legacy < sampled);
        Assert.Contains("'.passed == true'", script, StringComparison.Ordinal);
        Assert.Contains("twin-rebuild.sh semantic", script, StringComparison.Ordinal);
    }

    [Fact]
    public void RebuildsRunOnlyAsTheOperatorMaintenanceJob()
    {
        // ADR-064: the forced semantic rebuild and the full double rebuild live in twin-rebuild.sh, run by the
        // Twin maintenance workflow on demand.
        var root = RepoRoot();
        var script = File.ReadAllText(Path.Combine(root, "deploy", "scripts", "twin-rebuild.sh"));
        Assert.Contains("/api/admin/rebuild?wait=false${force}", script, StringComparison.Ordinal);
        Assert.Contains("\"&force=true\"", script, StringComparison.Ordinal);
        Assert.Contains(".lastReport.identical == true", script, StringComparison.Ordinal);
        Assert.Contains("/api/admin/rebuild/cancel", script, StringComparison.Ordinal);
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "twin-maintenance.yml"));
        Assert.Contains("workflow_dispatch:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("push:", workflow, StringComparison.Ordinal);
        Assert.Contains("bash deploy/scripts/twin-rebuild.sh \"$OPERATION\"", workflow, StringComparison.Ordinal);
        Assert.Contains("::add-mask::", workflow, StringComparison.Ordinal);
        // ADR-066: the reconciliation backfill is a maintenance job too, detached from the ingress timeout.
        Assert.Contains("/api/admin/backfill/history?days=${DAYS}&wait=false", workflow, StringComparison.Ordinal);
        Assert.Contains("bash deploy/scripts/raw-retention.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("/api/admin/retention/run?wait=false", File.ReadAllText(Path.Combine(root, "deploy", "scripts", "raw-retention.sh")), StringComparison.Ordinal);
    }

    [Fact]
    public void TheWeeklyJournalCompactionRunbookEmbedsTheMaintenanceScriptsAndRunsSundayNightsCentral()
    {
        // ADR-068: the runbook needs no package; its step embeds the two scripts (base64) and fails on any error.
        var root = RepoRoot();
        var runbook = File.ReadAllText(Path.Combine(root, "deploy", "octopus", "terraform", "runbook.tf"));
        var step = File.ReadAllText(Path.Combine(root, "deploy", "octopus", "runbooks", "journal-compaction.sh"));
        var config = File.ReadAllText(Path.Combine(root, ".github", "workflows", "octopus-config.yml"));
        Assert.Contains("base64encode(file(\"${path.module}/../../scripts/journal-retention.sh\"))", runbook, StringComparison.Ordinal);
        Assert.Contains("base64encode(file(\"${path.module}/../../scripts/raw-retention.sh\"))", runbook, StringComparison.Ordinal);
        Assert.Contains("timezone    = \"Central Standard Time\"", runbook, StringComparison.Ordinal);
        // In lifecycle order (tdd -> uat -> staging -> prod); a trigger exists only for an environment the space has.
        foreach (var cron in new[] { "tdd     = \"0 45 2 * * Sun\"", "uat     = \"0 15 3 * * Sun\"", "staging = \"0 30 3 * * Sun\"", "prod    = \"0 45 3 * * Sun\"" })
        {
            Assert.Contains(cron, runbook, StringComparison.Ordinal);
        }
        Assert.Contains("if contains(local.present_environments, name)", runbook, StringComparison.Ordinal);
        Assert.Contains("'__JOURNAL_RETENTION_SH__'", step, StringComparison.Ordinal);
        Assert.Contains("'__RAW_RETENTION_SH__'", step, StringComparison.Ordinal);
        Assert.Contains("set -euo pipefail", step, StringComparison.Ordinal);
        Assert.DoesNotContain("#{", step, StringComparison.Ordinal);
        Assert.DoesNotContain("echo \"$TWIN_API_KEY", step, StringComparison.Ordinal);
        Assert.Contains("runbookSnapshots?publish=true", config, StringComparison.Ordinal);
    }

    [Fact]
    public void JournalRetentionIsAnOperatorJobOfOneDayPerCall()
    {
        // ADR-067: one journal day per call, detached from the ingress timeout, retried while another job holds the lock.
        var root = RepoRoot();
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "twin-maintenance.yml"));
        var script = File.ReadAllText(Path.Combine(root, "deploy", "scripts", "journal-retention.sh"));
        Assert.Contains("journal-retention]", workflow, StringComparison.Ordinal);
        Assert.Contains("bash deploy/scripts/journal-retention.sh \"$CALLS\" \"$REORGANIZE\"", workflow, StringComparison.Ordinal);
        Assert.Contains("/api/admin/journal-retention/run?maxDays=1&reorganize=$1&wait=false", script, StringComparison.Ordinal);
        Assert.Contains("/api/admin/journal-retention/status", script, StringComparison.Ordinal);
        Assert.Contains(".lastReport.skipped", script, StringComparison.Ordinal);
        Assert.DoesNotContain("echo \"$TWIN_API_KEY", script, StringComparison.Ordinal);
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
