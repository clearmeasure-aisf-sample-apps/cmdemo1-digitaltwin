using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Observation;

namespace DigitalTwin.Core.Normalization;

/// <summary>What the poll already knows about the deployment whose task details are parsed.</summary>
public sealed record OctopusDeploymentContext(
    string TaskId,
    string DeploymentId,
    string? ReleaseId,
    string ProjectSlug,
    string StageName,
    string? Version,
    string ServerUri,
    string SpaceId);

/// <summary>
/// Turns an Octopus task's activity tree (<c>/tasks/{id}/details?verbose=false&amp;tail=0</c>) into one neutral step fact per
/// deployment step (#82). Log text is never read or kept. Malformed input gives no facts; it never throws.
/// </summary>
public static partial class OctopusTaskDetailsParser
{
    public const string StepFinishedType = "twin.octopus.step.finished";
    public const string StepSubjectType = "deploymentStep";

    [GeneratedRegex(@"^Step\s+(?<n>\d+):\s*(?<name>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex StepName();

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<ObservedEvent> Parse(string detailsJson, OctopusDeploymentContext context, IngestionChannel channel, DateTimeOffset ingestedAt, PlatformDefinition? system = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var platform = system ?? PlatformDefinition.Default;
        if (string.IsNullOrWhiteSpace(detailsJson))
        {
            return [];
        }
        try
        {
            using var doc = JsonDocument.Parse(detailsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("ActivityLogs", out var roots)
                || roots.ValueKind != JsonValueKind.Array)
            {
                return [];
            }
            // The deployment's root activity ("Deploy {project} release {version} to {env}"); compliance policies are a sibling.
            var deployment = roots.EnumerateArray().FirstOrDefault(r => (Str(r, "Name") ?? "").StartsWith("Deploy ", StringComparison.Ordinal));
            if (deployment.ValueKind != JsonValueKind.Object || !deployment.TryGetProperty("Children", out var children) || children.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var facts = new List<ObservedEvent>();
            var ordinal = 0;
            foreach (var activity in children.EnumerateArray())
            {
                var rawName = Str(activity, "Name") ?? "";
                var match = StepName().Match(rawName);
                // Steps are "Step N: name"; "Acquire packages" is a step too (a package failure fails the deployment).
                if (!match.Success && rawName != "Acquire packages")
                {
                    continue;
                }
                ordinal++;
                var activityId = Str(activity, "Id") ?? $"{context.TaskId}#{ordinal}";
                var status = Str(activity, "Status") ?? "Pending";
                var outcome = Outcome(status);
                if (outcome is null)
                {
                    continue; // Running or pending: only finished steps are facts in this slice.
                }
                var name = match.Success ? match.Groups["name"].Value.Trim() : rawName;
                int? stepNumber = match.Success && int.TryParse(match.Groups["n"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
                var started = Date(activity, "Started");
                var ended = Date(activity, "Ended");
                var duration = started is { } s && ended is { } e && e >= s ? Math.Round((e - s).TotalSeconds, 1) : (double?)null;
                var verb = outcome.Value switch
                {
                    EventOutcome.Success => "passed",
                    EventOutcome.Failure => "failed",
                    EventOutcome.Skipped => "skipped",
                    _ => "canceled"
                };
                var key = activityId.Contains('/', StringComparison.Ordinal) ? activityId[(activityId.LastIndexOf('/') + 1)..] : activityId;
                var payload = new
                {
                    taskId = context.TaskId,
                    deploymentId = context.DeploymentId,
                    releaseId = context.ReleaseId,
                    project = context.ProjectSlug,
                    environment = context.StageName,
                    version = context.Version,
                    ordinal,
                    stepNumber,
                    stepName = name,
                    status,
                    warning = status == "SuccessWithWarning",
                    stepStartedAt = started,
                    stepCompletedAt = ended,
                    durationSeconds = duration
                };
                facts.Add(new ObservedEvent
                {
                    EventId = $"{context.TaskId}:{key}",
                    IdempotencyKey = $"octopus:step:{context.TaskId}:{key}",
                    Source = EventSourceKind.Octopus,
                    SourceEventId = activityId,
                    EventType = StepFinishedType,
                    SubjectType = StepSubjectType,
                    SubjectId = context.DeploymentId,
                    Predicate = "finished",
                    OccurredAt = ended ?? started ?? ingestedAt,
                    IngestedAt = ingestedAt,
                    Channel = channel,
                    CorrelationId = context.DeploymentId,
                    ChainId = context.ReleaseId ?? context.DeploymentId,
                    PipelineId = platform.ResolvePipelineIdFromOctopusProject(context.ProjectSlug),
                    StageName = context.StageName,
                    DeployableName = platform.ResolveDeployableFromOctopusProject(context.ProjectSlug),
                    Outcome = outcome.Value,
                    Summary = $"Step '{name}' {verb} in Deploy {context.ProjectSlug} release {context.Version ?? "?"} to {context.StageName}",
                    SourceUrl = $"{context.ServerUri.TrimEnd('/')}/app#/{context.SpaceId}/tasks/{context.TaskId}",
                    PayloadJson = JsonSerializer.Serialize(payload, PayloadJson)
                });
            }
            return facts;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Octopus activity status to a fact outcome; null while the step is still running or pending, or its status is unknown.</summary>
    public static EventOutcome? Outcome(string status) => status switch
    {
        "Success" or "SuccessWithWarning" => EventOutcome.Success,
        "Failed" => EventOutcome.Failure,
        "Skipped" => EventOutcome.Skipped,
        "Canceled" => EventOutcome.Canceled,
        // Running, pending or a status this parser does not know: not a finished step, so no fact (never shown as running).
        _ => null
    };

    private static string? Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static DateTimeOffset? Date(JsonElement el, string name)
        => Str(el, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.ToUniversalTime() : null;
}
