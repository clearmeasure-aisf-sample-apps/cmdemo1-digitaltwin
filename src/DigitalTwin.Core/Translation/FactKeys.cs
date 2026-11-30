namespace DigitalTwin.Core.Translation;

/// <summary>
/// Neutral vendor keys read from a fact's stored payload in step 1 (Observe), so step 2 (Translate) never parses vendor JSON.
/// Every member is optional: a key the payload lacks is null.
/// </summary>
public sealed record FactKeys
{
    public static FactKeys None { get; } = new();

    /// <summary>GitHub workflow run id (for a run, or the run a job belongs to).</summary>
    public long? RunId { get; init; }

    public int? RunAttempt { get; init; }
    public string? WorkflowName { get; init; }
    public DateTimeOffset? RunStartedAt { get; init; }
    public long? JobId { get; init; }

    /// <summary>Job or check name: the build step's name.</summary>
    public string? StepName { get; init; }

    public DateTimeOffset? StepStartedAt { get; init; }
    public DateTimeOffset? StepCompletedAt { get; init; }
    public int? PullRequest { get; init; }
    public string? Commit { get; init; }
    public string? Branch { get; init; }

    /// <summary>Azure resource id (ARM path) for Event Grid and Resource Graph facts.</summary>
    public string? ResourceId { get; init; }

    public string? ResourceGroup { get; init; }

    /// <summary>Octopus deployment step (#82): the process step number ("Step N").</summary>
    public int? StepNumber { get; init; }

    /// <summary>Octopus deployment step (#82): finished with warnings.</summary>
    public bool? StepWarning { get; init; }

    /// <summary>A build step's numbers from the build-step metrics convention (#83).</summary>
    public BuildStepMetrics? Metrics { get; init; }
}
