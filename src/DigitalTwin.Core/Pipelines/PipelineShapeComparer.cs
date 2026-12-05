namespace DigitalTwin.Core.Pipelines;

public enum PipelineDriftSeverity
{
    Info,
    Medium,
    High
}

/// <summary>One difference between the approved baseline and the discovered shape, in the system's own names.</summary>
public sealed record PipelineDriftFinding(string Kind, string Subject, string Title, PipelineDriftSeverity Severity);

/// <summary>Finding kinds.</summary>
public static class PipelineDriftKinds
{
    public const string SignOffRemoved = "signOffRemoved";
    public const string EnvironmentSkipped = "environmentSkipped";
    public const string PhaseNowAutomatic = "phaseNowAutomatic";
    public const string ProjectMissing = "projectMissing";
    public const string DeploymentStepRemoved = "deploymentStepRemoved";
    public const string DeploymentStepScopeChanged = "deploymentStepScopeChanged";
    public const string DeploymentStepDisabled = "deploymentStepDisabled";
    public const string DeploymentStepAdded = "deploymentStepAdded";
    public const string BuildMissing = "buildMissing";
    public const string BuildStepRemoved = "buildStepRemoved";
    public const string BuildStepAdded = "buildStepAdded";
    public const string IntegrationBuildChanged = "integrationBuildChanged";
    public const string ProjectAdded = "projectAdded";
    public const string BuildAdded = "buildAdded";
    public const string ResourceRemoved = "resourceRemoved";
    public const string ResourceAdded = "resourceAdded";
}

/// <summary>Pure comparison of an approved baseline with a discovered shape. Removing a gate or skipping an environment is High.</summary>
public static class PipelineShapeComparer
{
    public static IReadOnlyList<PipelineDriftFinding> Compare(PipelineShape baseline, PipelineShape current)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);
        if (baseline.Fingerprint == current.Fingerprint)
        {
            return [];
        }
        var findings = new List<PipelineDriftFinding>();
        CompareProjects(baseline, current, findings);
        CompareBuilds(baseline, current, findings);
        CompareInfrastructure(baseline, current, findings);
        return [.. findings
            .Distinct()
            .OrderByDescending(f => f.Severity)
            .ThenBy(f => f.Subject, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Title, StringComparer.Ordinal)];
    }

    private static void CompareProjects(PipelineShape baseline, PipelineShape current, List<PipelineDriftFinding> findings)
    {
        var now = current.Projects.ToDictionary(p => p.Slug, StringComparer.OrdinalIgnoreCase);
        foreach (var before in baseline.Projects)
        {
            if (!now.TryGetValue(before.Slug, out var after))
            {
                findings.Add(new(PipelineDriftKinds.ProjectMissing, before.Slug, $"Release project {before.Slug} is no longer discovered", PipelineDriftSeverity.Medium));
                continue;
            }
            foreach (var env in before.GatedEnvironments.Except(after.GatedEnvironments, StringComparer.OrdinalIgnoreCase))
            {
                findings.Add(new(PipelineDriftKinds.SignOffRemoved, before.Slug, $"{PipelineShape.Label(env)} sign-off gate removed", PipelineDriftSeverity.High));
            }
            foreach (var env in before.PromotionOrder.Except(after.PromotionOrder, StringComparer.OrdinalIgnoreCase))
            {
                findings.Add(new(PipelineDriftKinds.EnvironmentSkipped, before.Slug, $"{PipelineShape.Label(env)} skipped in promotion order", PipelineDriftSeverity.High));
            }
            var phasesAfter = after.Phases.SelectMany(p => p.Environments.Select(e => (Env: e, p.Automatic))).GroupBy(x => x.Env, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Automatic, StringComparer.OrdinalIgnoreCase);
            foreach (var phase in before.Phases.Where(p => !p.Automatic))
            {
                foreach (var env in phase.Environments.Where(e => phasesAfter.TryGetValue(e, out var automatic) && automatic))
                {
                    findings.Add(new(PipelineDriftKinds.PhaseNowAutomatic, before.Slug, $"Releases now enter {PipelineShape.Label(env)} automatically", PipelineDriftSeverity.Medium));
                }
            }
            CompareSteps(before, after, findings);
        }
        foreach (var added in current.Projects.Where(p => baseline.Projects.All(b => !b.Slug.Equals(p.Slug, StringComparison.OrdinalIgnoreCase))))
        {
            findings.Add(new(PipelineDriftKinds.ProjectAdded, added.Slug, $"Release project {added.Slug} added", PipelineDriftSeverity.Info));
        }
    }

    /// <summary>
    /// Azure resources per environment (#80 slice 3). A baseline approved before infrastructure was read has none, and is not
    /// compared on it: every resource would otherwise show as added.
    /// </summary>
    private static void CompareInfrastructure(PipelineShape baseline, PipelineShape current, List<PipelineDriftFinding> findings)
    {
        if (baseline.Infrastructure.Count == 0)
        {
            return;
        }
        var before = ResourcePairs(baseline);
        var after = ResourcePairs(current);
        findings.AddRange(before.Except(after).Select(r => new PipelineDriftFinding(
            PipelineDriftKinds.ResourceRemoved, r.Environment, $"Azure resource {r.Resource} removed from {PipelineShape.Label(r.Environment)}", PipelineDriftSeverity.Medium)));
        findings.AddRange(after.Except(before).Select(r => new PipelineDriftFinding(
            PipelineDriftKinds.ResourceAdded, r.Environment, $"Azure resource {r.Resource} added to {PipelineShape.Label(r.Environment)}", PipelineDriftSeverity.Info)));
    }

    private static HashSet<(string Environment, string Resource)> ResourcePairs(PipelineShape shape)
        => [.. shape.Infrastructure.SelectMany(e => e.Resources.Select(r => (e.Environment.ToLowerInvariant(), r.ToLowerInvariant())))];

    private static void CompareSteps(ProjectShape before, ProjectShape after, List<PipelineDriftFinding> findings)
    {
        var stepsAfter = after.Steps.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var step in before.Steps.Where(s => !s.Disabled))
        {
            if (!stepsAfter.TryGetValue(step.Name, out var now))
            {
                if (step.Kind != DeploymentStepKinds.SignOffGate)
                {
                    findings.Add(new(PipelineDriftKinds.DeploymentStepRemoved, before.Slug, $"Deployment step '{step.Name}' removed", PipelineDriftSeverity.Medium));
                }
                continue;
            }
            if (now.Disabled)
            {
                if (step.Kind != DeploymentStepKinds.SignOffGate)
                {
                    findings.Add(new(PipelineDriftKinds.DeploymentStepDisabled, before.Slug, $"Deployment step '{step.Name}' disabled", PipelineDriftSeverity.Medium));
                }
                continue;
            }
            var was = before.EnvironmentsOf(step);
            var isNow = after.EnvironmentsOf(now);
            if (step.Kind != DeploymentStepKinds.SignOffGate && !was.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(isNow.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase))
            {
                var labels = isNow.Count == 0 ? "no environment" : string.Join(", ", isNow.Select(PipelineShape.Label));
                findings.Add(new(PipelineDriftKinds.DeploymentStepScopeChanged, before.Slug, $"Deployment step '{step.Name}' now runs in {labels}", PipelineDriftSeverity.Medium));
            }
        }
        foreach (var step in after.Steps.Where(s => before.Steps.All(b => !b.Name.Equals(s.Name, StringComparison.OrdinalIgnoreCase))))
        {
            findings.Add(new(PipelineDriftKinds.DeploymentStepAdded, before.Slug, $"Deployment step '{step.Name}' added", PipelineDriftSeverity.Info));
        }
    }

    private static void CompareBuilds(PipelineShape baseline, PipelineShape current, List<PipelineDriftFinding> findings)
    {
        static string Key(BuildShape b) => $"{b.Repository}|{b.Workflow}";
        var now = current.Builds.GroupBy(Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var before in baseline.Builds)
        {
            var subject = $"{before.Repository}: {before.Workflow}";
            if (!now.TryGetValue(Key(before), out var after))
            {
                findings.Add(new(PipelineDriftKinds.BuildMissing, subject, $"Build '{before.Workflow}' no longer runs on the default branch", PipelineDriftSeverity.Medium));
                continue;
            }
            foreach (var job in before.Jobs.Except(after.Jobs, StringComparer.Ordinal))
            {
                findings.Add(new(PipelineDriftKinds.BuildStepRemoved, subject, $"Build step '{job}' removed from '{before.Workflow}'", PipelineDriftSeverity.Medium));
            }
            foreach (var job in after.Jobs.Except(before.Jobs, StringComparer.Ordinal))
            {
                findings.Add(new(PipelineDriftKinds.BuildStepAdded, subject, $"Build step '{job}' added to '{before.Workflow}'", PipelineDriftSeverity.Info));
            }
        }
        foreach (var repo in baseline.Builds.Concat(current.Builds).Select(b => b.Repository).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var was = baseline.Builds.FirstOrDefault(b => b.IsIntegrationBuild && b.Repository.Equals(repo, StringComparison.OrdinalIgnoreCase));
            var isNow = current.Builds.FirstOrDefault(b => b.IsIntegrationBuild && b.Repository.Equals(repo, StringComparison.OrdinalIgnoreCase));
            if (was is not null && !string.Equals(was.Workflow, isNow?.Workflow, StringComparison.Ordinal))
            {
                findings.Add(new(PipelineDriftKinds.IntegrationBuildChanged, repo,
                    $"Integration build changed from '{was.Workflow}' to {(isNow is null ? "none" : $"'{isNow.Workflow}'")}", PipelineDriftSeverity.Medium));
            }
        }
        foreach (var added in current.Builds.Where(b => baseline.Builds.All(x => !Key(x).Equals(Key(b), StringComparison.OrdinalIgnoreCase))))
        {
            findings.Add(new(PipelineDriftKinds.BuildAdded, $"{added.Repository}: {added.Workflow}", $"Build '{added.Workflow}' added", PipelineDriftSeverity.Info));
        }
    }
}
