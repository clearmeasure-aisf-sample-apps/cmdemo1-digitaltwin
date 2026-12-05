using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Core.Translation;

/// <summary>Domain event names in the system's ubiquitous language (#75 catalog v1): the Work, Change, Build, Release, Deploy, Promote, Rollout, Health and Done phases.</summary>
public static class DomainEventTypes
{
    public const string WorkItemOpened = nameof(WorkItemOpened);
    public const string WorkItemClosed = nameof(WorkItemClosed);

    public const string ChangeProposed = nameof(ChangeProposed);
    public const string ChangeUpdated = nameof(ChangeUpdated);
    public const string ChangeReviewed = nameof(ChangeReviewed);
    public const string ChangeMerged = nameof(ChangeMerged);
    public const string ChangeAbandoned = nameof(ChangeAbandoned);

    /// <summary>The change reached production and passed the health window (a prod RolledOut whose release names its commit).</summary>
    public const string ChangeDelivered = nameof(ChangeDelivered);

    public const string BuildStarted = nameof(BuildStarted);
    public const string BuildStepStarted = nameof(BuildStepStarted);
    public const string BuildStepCompleted = nameof(BuildStepCompleted);
    public const string BuildSucceeded = nameof(BuildSucceeded);
    public const string BuildFailed = nameof(BuildFailed);
    public const string BuildCanceled = nameof(BuildCanceled);
    public const string ArtifactPublished = nameof(ArtifactPublished);

    public const string ReleaseCreated = nameof(ReleaseCreated);

    public const string DeploymentQueued = nameof(DeploymentQueued);
    public const string DeploymentStarted = nameof(DeploymentStarted);
    public const string DeploymentStepStarted = nameof(DeploymentStepStarted);
    public const string DeploymentStepCompleted = nameof(DeploymentStepCompleted);
    public const string DeploymentSucceeded = nameof(DeploymentSucceeded);
    public const string DeploymentFailed = nameof(DeploymentFailed);
    public const string DeploymentCanceled = nameof(DeploymentCanceled);

    public const string ReleasePromoted = nameof(ReleasePromoted);
    public const string RolledOut = nameof(RolledOut);

    public const string StageUnhealthy = nameof(StageUnhealthy);
    public const string StageRecovered = nameof(StageRecovered);

    /// <summary>The system's discovered pipeline shape changed (#80); the differences are the evidence.</summary>
    public const string PipelineShapeChanged = nameof(PipelineShapeChanged);

    /// <summary>ACL catch-all: an observed change in a system's infrastructure that no rule explains. Never dropped.</summary>
    public const string UnrecognizedInfrastructureChange = nameof(UnrecognizedInfrastructureChange);

    public static IReadOnlyList<string> All { get; } =
    [
        WorkItemOpened, WorkItemClosed,
        ChangeProposed, ChangeUpdated, ChangeReviewed, ChangeMerged, ChangeAbandoned,
        BuildStarted, BuildStepStarted, BuildStepCompleted, BuildSucceeded, BuildFailed, BuildCanceled, ArtifactPublished,
        ReleaseCreated,
        DeploymentQueued, DeploymentStarted, DeploymentStepStarted, DeploymentStepCompleted, DeploymentSucceeded, DeploymentFailed, DeploymentCanceled,
        ReleasePromoted, RolledOut, ChangeDelivered,
        StageUnhealthy, StageRecovered,
        PipelineShapeChanged,
        UnrecognizedInfrastructureChange
    ];
}

/// <summary>How sure the twin is that a release is running: confirmed (deployment, new revision, healthy window) or partial (no revision observed).</summary>
public static class RolloutConfidence
{
    public const string Confirmed = "confirmed";
    public const string Partial = "partial";
}

/// <summary>Kinds of build and deployment steps (gate ids from the pipeline standard).</summary>
public static class StepKinds
{
    public const string Compile = "compile";
    public const string UnitTests = "unitTests";
    public const string IntegrationTests = "integrationTests";
    public const string AcceptanceTests = "acceptanceTests";
    public const string StaticAnalysis = "staticAnalysis";
    public const string ArchitectureRules = "architectureRules";
    public const string CoverageRatchet = "coverageRatchet";
    public const string SecurityScan = "securityScan";
    public const string SignOffGate = "signOffGate";
    public const string Other = "other";
}

/// <summary>A step's outcome in domain terms.</summary>
public static class StepOutcomes
{
    public const string Running = "running";
    public const string Waiting = "waiting";
    public const string Passed = "passed";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
    public const string Canceled = "canceled";
    public const string Answered = "answered";
}

/// <summary>
/// One event in a system's language, derived from journal facts. A projection: the same facts always give the same
/// events and ids. <see cref="Id"/> hashes the translator version, the rule and the event's logical key.
/// </summary>
public sealed record DomainEvent
{
    public const int CurrentSchemaVersion = 1;

    public required string Id { get; init; }
    public required string Type { get; init; }
    public required string Title { get; init; }
    public required string SystemId { get; init; }
    public required string RuleId { get; init; }
    public required DateTimeOffset OccurredAt { get; init; }
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string TranslatorVersion { get; init; } = TranslationRules.Version;
    public string? RepositoryId { get; init; }
    public string? PipelineId { get; init; }
    public string? Deployable { get; init; }
    public string? Stage { get; init; }
    public string? Version { get; init; }
    public string? Commit { get; init; }
    public int? PullRequest { get; init; }
    public string? BuildId { get; init; }
    public string? DeploymentId { get; init; }
    public string? StepName { get; init; }
    public string? StepKind { get; init; }
    public string? Outcome { get; init; }
    public string? Actor { get; init; }
    public double? DurationSeconds { get; init; }

    /// <summary>RolledOut and ChangeDelivered: <see cref="RolloutConfidence"/>.</summary>
    public string? Confidence { get; init; }

    /// <summary>BuildStepCompleted from a metrics check (#83): the step's numbers.</summary>
    public BuildStepMetrics? Metrics { get; init; }

    /// <summary>BuildSucceeded and BuildFailed: the metrics reports of the build's steps, one per kind and suite (#75 slice 3b).</summary>
    public IReadOnlyList<BuildStepMetrics> StepMetrics { get; init; } = [];

    /// <summary>DeploymentStepCompleted from task details (#82): the step's number and whether it finished with warnings.</summary>
    public DeploymentStepMetrics? DeploymentMetrics { get; init; }

    /// <summary>Terminal deployment events: how the deployment's steps finished.</summary>
    public DeploymentStepTotals? StepTotals { get; init; }

    /// <summary>Terminal build and deployment events: the steps the discovered pipeline shape expected against the steps that ran (#80).</summary>
    public StepCoverage? StepCoverage { get; init; }
    public IReadOnlyList<string> DecidingSteps { get; init; } = [];
    public IReadOnlyList<string> EvidenceKeys { get; init; } = [];
    public IReadOnlyList<long> EvidenceEventIds { get; init; } = [];
}

/// <summary>A deployment step's numbers from task details: its process step number and whether it finished with warnings. Logs are never read.</summary>
public sealed record DeploymentStepMetrics(int? StepNumber, bool Warning);

/// <summary>How a deployment's steps finished, and the sum of their durations in seconds.</summary>
public sealed record DeploymentStepTotals(int Passed, int Failed, int Skipped, int Canceled, int Warnings, double StepSeconds);

/// <summary>
/// The steps the discovered pipeline shape (#80, <see cref="ShapeFingerprint"/>) expected for one build or deployment, against what ran.
/// <see cref="Missing"/>: expected and never ran. <see cref="NotReached"/>: expected after the step a failed or canceled deployment
/// stopped at. <see cref="Skipped"/>: expected but skipped by its condition (a skipped GitHub job, an Octopus step whose condition was
/// not met); not a gap. <see cref="Unexpected"/>: ran but is not in the shape for that environment. Names in shape order, then by name.
/// </summary>
public sealed record StepCoverage(
    string ShapeFingerprint,
    IReadOnlyList<string> Expected,
    IReadOnlyList<string> Ran,
    IReadOnlyList<string> Missing,
    IReadOnlyList<string> Unexpected,
    IReadOnlyList<string> NotReached,
    IReadOnlyList<string> Skipped)
{
    public bool IsComplete => Missing.Count == 0 && Unexpected.Count == 0;
}

public enum TranslationOutcome
{
    /// <summary>The fact produced a domain event.</summary>
    Translated,

    /// <summary>The fact is further evidence of an event another fact produced (redelivery, a resource write inside a deployment).</summary>
    Correlated,

    /// <summary>An explicit rule ignores this fact, with a reason.</summary>
    Ignored,

    /// <summary>No rule explains the fact: an <see cref="DomainEventTypes.UnrecognizedInfrastructureChange"/>, or a fact no system claims.</summary>
    Unrecognized
}

/// <summary>What happened to one fact. Every fact gets exactly one.</summary>
public sealed record FactDisposition(string IdempotencyKey, long FactId, TranslationOutcome Outcome, string RuleId, string? Reason, string? DomainEventId);

/// <summary>One fact handed to the translator with its route (#79) and its step-1 keys.</summary>
public sealed record TranslationInput(ObservedEvent Fact, FactRoute Route, FactKeys Keys);

public sealed record TranslationResult(IReadOnlyList<DomainEvent> Events, IReadOnlyList<FactDisposition> Dispositions);
