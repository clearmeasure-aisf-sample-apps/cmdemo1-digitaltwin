namespace DigitalTwin.Core.Translation;

public enum RuleAction
{
    /// <summary>A translator turns the fact into a domain event (or correlates it with one).</summary>
    Translate,

    /// <summary>The fact is deliberately not a domain event; <see cref="TranslationRule.Description"/> says why.</summary>
    Ignore,

    /// <summary>The fact is a change no rule can explain yet: an <see cref="DomainEventTypes.UnrecognizedInfrastructureChange"/>.</summary>
    Unrecognized
}

/// <summary>One decision for a fact type: exact type, or a prefix when <see cref="IsPrefix"/>. Exact beats prefix; longer prefix beats shorter.</summary>
public sealed record TranslationRule(string Id, string Match, bool IsPrefix, RuleAction Action, string Description);

/// <summary>
/// The active translation rule set. Every fact type the twin journals has a decision here (a test enforces it against
/// <c>SourceEventCatalog</c>), so a new source event forces an explicit choice instead of silently falling through.
/// </summary>
public static class TranslationRules
{
    /// <summary>Bump when a rule or translator changes meaning; it is part of every domain event id.</summary>
    public const string Version = "1.6.0";

    public const string NoRuleId = "no-rule";
    public const string PlatformOwnRuleId = "platform.own";
    public const string UnclaimedRuleId = "platform.unclaimed";

    public const string ChangeProposed = "change.proposed";
    public const string ChangeUpdated = "change.updated";
    public const string ChangeReviewed = "change.reviewed";
    public const string ChangeMerged = "change.merged";
    public const string ChangeAbandoned = "change.abandoned";
    public const string BuildStarted = "build.started";
    public const string BuildFinished = "build.finished";
    public const string BuildStepStarted = "build.step.started";
    public const string BuildStepCompleted = "build.step.completed";
    public const string BuildStepMetrics = "build.step.metrics";
    public const string ArtifactPublished = "artifact.published";
    public const string ReleaseCreated = "release.created";
    public const string DeploymentQueued = "deployment.queued";
    public const string DeploymentStarted = "deployment.started";
    public const string DeploymentSucceeded = "deployment.succeeded";
    public const string DeploymentFailed = "deployment.failed";
    public const string DeploymentCanceled = "deployment.canceled";
    public const string DeploymentStep = "deployment.step";
    public const string SignOffWaiting = "signoff.waiting";
    public const string SignOffAnswered = "signoff.answered";
    public const string ReleasePromoted = "release.promoted";
    public const string RolledOut = "rollout";
    public const string ChangeDelivered = "change.delivered";
    public const string HealthIncident = "health.incident";
    public const string StageRecovered = "health.recovered";
    public const string WorkItemOpened = "work.opened";
    public const string WorkItemClosed = "work.closed";
    public const string RevisionChanged = "azure.revision";
    public const string AzureChange = "azure.change";
    public const string OctopusConfigChanged = "octopus.config";
    public const string PipelineShapeChanged = "pipeline.shape";
    public const string OctopusUnexplained = "octopus.unexplained";


    private static readonly string[] AdministrationAreas =
        ["apiKey", "certificate", "license", "login", "mcpOAuth", "oauth", "signingKey", "usageDeclaration", "usage", "user", "ipAddress"];

    public static IReadOnlyList<TranslationRule> All { get; } =
    [
        // Work
        T(WorkItemOpened, "dev.cdevents.ticket.created", "Work item (issue) opened"),
        T(WorkItemClosed, "dev.cdevents.ticket.closed", "Work item (issue) closed"),
        // Change
        T(ChangeProposed, "dev.cdevents.change.created", "Pull request opened or reopened"),
        T(ChangeUpdated, "dev.cdevents.change.updated", "Pull request updated (commits, review requested, ready for review)"),
        T(ChangeReviewed, "dev.cdevents.change.reviewed", "Review submitted"),
        T(ChangeMerged, "dev.cdevents.change.merged", "Pull request merged"),
        T(ChangeAbandoned, "dev.cdevents.change.abandoned", "Pull request closed without merge"),

        // Build
        T(BuildStarted, "dev.cdevents.pipelineRun.queued", "Workflow run requested"),
        T(BuildStarted, "dev.cdevents.pipelineRun.started", "Workflow run in progress"),
        T(BuildFinished, "dev.cdevents.pipelineRun.finished", "Workflow run completed: succeeded, failed or canceled"),
        T(BuildStepStarted, "dev.cdevents.taskRun.started", "Workflow job started: a build step"),
        T(BuildStepCompleted, "dev.cdevents.taskRun.finished", "Workflow job completed: a build step with its outcome"),
        T(BuildStepMetrics, "twin.build.metrics.reported", "Named metrics check (docs/build-step-metrics.md): a build step with its numbers"),
        T(ArtifactPublished, "dev.cdevents.artifact.published", "Package or release published"),

        // Release and deploy
        T(ReleaseCreated, "twin.octopus.release.created", "Octopus release created"),
        T(DeploymentQueued, "twin.octopus.deployment.queued", "Deployment queued"),
        T(DeploymentStarted, "twin.octopus.deployment.started", "Deployment started"),
        T(DeploymentStarted, "twin.octopus.deployment.resumed", "Deployment resumed (same deployment as its start)"),
        T(DeploymentSucceeded, "dev.cdevents.service.deployed", "Deployment succeeded"),
        T(DeploymentFailed, "twin.octopus.deployment.failed", "Deployment failed"),
        T(DeploymentFailed, "twin.octopus.interruption.guidedFailure", "Guided failure raised: the deployment failed"),
        T(DeploymentCanceled, "twin.octopus.deployment.canceled", "Deployment canceled"),
        T(DeploymentCanceled, "twin.octopus.task.canceled", "Deployment task canceled"),
        T(DeploymentStep, "twin.octopus.step.finished", "Deployment step finished (Octopus task details): its outcome and duration; a sign-off step is the same event as the interruption answer"),
        T(SignOffWaiting, "twin.octopus.interruption.manual", "Manual intervention raised: the deployment's sign-off gate step is waiting"),
        T(SignOffAnswered, "twin.octopus.interruption.submitted", "Manual intervention answered: the sign-off gate step completed"),

        // Health: failed probes become unhealthy episodes; a healthy window after a deployment is its rollout
        T(HealthIncident, "dev.cdevents.incident.detected", "Failed health probe: part of a StageUnhealthy episode (StageRecovered once probes stop failing)"),
        // Infrastructure: explained by a deployment of the same stage, otherwise unrecognized
        T(RevisionChanged, "twin.azure.revision.changed", "Container App revision activated: part of a deployment, else unrecognized"),
        T(AzureChange, "dev.cdevents.environment.modified", "Azure resource write: part of a deployment, else unrecognized"),
        T(AzureChange, "dev.cdevents.environment.deleted", "Azure resource delete: part of a deployment, else unrecognized"),
        T(AzureChange, "twin.azure.", "Azure resource change: part of a deployment, else unrecognized", prefix: true),

        // Octopus configuration changes: unexplained until pipeline shape discovery (#80) explains them
        U(OctopusConfigChanged, "twin.octopus.process.changed", "Deployment process changed"),
        U(OctopusConfigChanged, "twin.octopus.variables.changed", "Variables changed"),
        U(OctopusConfigChanged, "twin.octopus.project.changed", "Project settings changed"),
        U(OctopusConfigChanged, "twin.octopus.trigger.changed", "Project trigger changed"),
        U(OctopusConfigChanged, "twin.octopus.runbook.changed", "Runbook changed"),
        U(OctopusConfigChanged, "twin.octopus.document.", "Octopus document created, modified or deleted", prefix: true),
        U(OctopusConfigChanged, "dev.cdevents.environment.created", "Octopus ephemeral environment created"),
        U(OctopusUnexplained, "twin.octopus.", "Octopus event with no lifecycle meaning yet", prefix: true),

        // The twin's own discovery: a system's pipeline shape changed (#80)
        T(PipelineShapeChanged, "twin.pipeline.shape.changed", "Discovered pipeline shape changed: before and after fingerprints with the differences"),

        // Explicit ignores
        I("twin.state.observed", "The twin's own read-model observation, not an infrastructure fact"),
        I("twin.drift.detected", "The twin's own drift finding, not an infrastructure fact"),
        I("twin.github.webhook.ping", "Webhook delivery check"),
        I("dev.cdevents.repository.modified", "Pushes are reported through the Change and Build events they trigger"),
        I("dev.cdevents.ticket.updated", "Work item edits and comments: the Work phase reports opened and closed"),
        I("dev.cdevents.branch.", "Branch housekeeping", prefix: true),
        I("dev.cdevents.tag.", "Tag housekeeping", prefix: true),
        I("dev.cdevents.build.", "Check runs and suites duplicate workflow jobs; metrics checks are twin.build.metrics.reported", prefix: true),
        I("dev.cdevents.taskRun.queued", "A queued job is reported when it starts"),
        I("dev.cdevents.taskRun.waiting", "A job waiting on a protection rule is reported when it starts"),
        I("dev.cdevents.artifact.deleted", "Package retention"),
        I("twin.github.", "GitHub activity outside a change's lifecycle (issues, comments, settings)", prefix: true),
        I("twin.octopus.interruption.assigned", "Taking responsibility for a gate does not change it"),
        I("twin.octopus.retention.", "Retention housekeeping", prefix: true),
        I("twin.octopus.rateLimit.", "Octopus API throttling, reported by connector health", prefix: true),
        I("twin.octopus.compliance.", "Compliance evaluation: reported as a deployment step with Octopus task details (#82)", prefix: true),
        I("twin.octopus.autoDeploy.", "Auto-deploy trigger: the deployment it starts is reported", prefix: true),
        I("twin.octopus.buildInformation.", "Build provenance attached to a release", prefix: true),
        I("twin.octopus.deployment.preconditionEvaluated", "Precondition evaluation: reported as a deployment step with task details (#82)"),
        I("twin.octopus.runbook.", "Operational runbook run, outside a change's lifecycle", prefix: true),
        I("twin.octopus.ephemeral.", "Ephemeral environment provisioning outcome", prefix: true),
        .. AdministrationAreas.Select(a => I($"twin.octopus.{a}.", "Platform administration, outside a change's lifecycle", prefix: true))
    ];

    private static readonly Dictionary<string, TranslationRule> Exact =
        All.Where(r => !r.IsPrefix).ToDictionary(r => r.Match, StringComparer.Ordinal);

    private static readonly TranslationRule[] Prefixes =
        [.. All.Where(r => r.IsPrefix).OrderByDescending(r => r.Match.Length)];

    /// <summary>The rule for a fact type, or null when none decides it (the fact is then unrecognized under <see cref="NoRuleId"/>).</summary>
    public static TranslationRule? Find(string eventType)
    {
        ArgumentNullException.ThrowIfNull(eventType);
        if (Exact.TryGetValue(eventType, out var rule))
        {
            return rule;
        }
        foreach (var prefix in Prefixes)
        {
            if (eventType.StartsWith(prefix.Match, StringComparison.Ordinal))
            {
                return prefix;
            }
        }
        return null;
    }

    /// <summary>Build step kind from a job or check name. Specific kinds are matched before the generic compile step.</summary>
    public static IReadOnlyList<(string Keyword, string Kind)> BuildStepKeywords { get; } =
    [
        ("acceptance", StepKinds.AcceptanceTests), ("playwright", StepKinds.AcceptanceTests), ("e2e", StepKinds.AcceptanceTests),
        ("integration", StepKinds.IntegrationTests),
        ("unit", StepKinds.UnitTests),
        ("architecture", StepKinds.ArchitectureRules),
        ("coverage", StepKinds.CoverageRatchet), ("crap", StepKinds.CoverageRatchet), ("ratchet", StepKinds.CoverageRatchet),
        ("codeql", StepKinds.SecurityScan), ("gitleaks", StepKinds.SecurityScan), ("security", StepKinds.SecurityScan),
        ("vulnerab", StepKinds.SecurityScan), ("dependency-review", StepKinds.SecurityScan),
        ("qodana", StepKinds.StaticAnalysis), ("analy", StepKinds.StaticAnalysis), ("lint", StepKinds.StaticAnalysis),
        ("build", StepKinds.Compile), ("compile", StepKinds.Compile)
    ];

    public static string ClassifyBuildStep(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return StepKinds.Other;
        }
        foreach (var (keyword, kind) in BuildStepKeywords)
        {
            if (name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return kind;
            }
        }
        return StepKinds.Other;
    }

    private static TranslationRule T(string id, string match, string description, bool prefix = false)
        => new(id, match, prefix, RuleAction.Translate, description);

    private static TranslationRule U(string id, string match, string description, bool prefix = false)
        => new(id, match, prefix, RuleAction.Unrecognized, description);

    private static TranslationRule I(string match, string reason, bool prefix = false)
        => new("ignore." + match.TrimEnd('.'), match, prefix, RuleAction.Ignore, reason);
}
