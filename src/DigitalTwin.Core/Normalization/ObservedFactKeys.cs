using System.Globalization;
using System.Text.Json;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Translation;

namespace DigitalTwin.Core.Normalization;

/// <summary>
/// Step 1 of the anti-corruption layer for keys the fact row does not carry: reads them from the stored vendor payload
/// (webhook or poll shape). Never throws; a malformed or foreign payload yields <see cref="FactKeys.None"/>.
/// </summary>
public static class ObservedFactKeys
{
    private const int MaxPayloadChars = 1024 * 1024;

    public static FactKeys Extract(ObservedEvent fact)
    {
        ArgumentNullException.ThrowIfNull(fact);
        var octopusStep = fact.Source == EventSourceKind.Octopus && fact.SubjectType == OctopusTaskDetailsParser.StepSubjectType;
        if (fact.Source is not (EventSourceKind.GitHub or EventSourceKind.Azure) && !octopusStep
            || string.IsNullOrWhiteSpace(fact.PayloadJson)
            || fact.PayloadJson.Length > MaxPayloadChars)
        {
            return FactKeys.None;
        }
        try
        {
            using var doc = JsonDocument.Parse(fact.PayloadJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return FactKeys.None;
            }
            if (IsStub(root))
            {
                return root.TryGetProperty(JournalPayload.KeysMember, out var kept) && kept.ValueKind == JsonValueKind.Object
                    ? kept.Deserialize<FactKeys>(IntakeJson.Options) ?? FactKeys.None
                    : FactKeys.None;
            }
            return octopusStep ? OctopusStep(root) : fact.Source == EventSourceKind.GitHub ? GitHub(fact, root) : Azure(root);
        }
        catch (JsonException)
        {
            return FactKeys.None;
        }
    }

    /// <summary>A journal payload that <see cref="JournalPayload.Bound"/> replaced; its keys travel in the stub.</summary>
    private static bool IsStub(JsonElement root)
        => root.TryGetProperty("omitted", out var omitted) && omitted.ValueKind == JsonValueKind.True;

    private static FactKeys GitHub(ObservedEvent fact, JsonElement root)
    {
        switch (fact.SubjectType)
        {
            case "pipelineRun":
                {
                    // Webhook: { workflow_run: {...} }. Poll (runs API): the run object itself.
                    var run = root.TryGetProperty("workflow_run", out var wr) && wr.ValueKind == JsonValueKind.Object ? wr : root;
                    return new FactKeys
                    {
                        RunId = Long(run, "id"),
                        RunAttempt = Int(run, "run_attempt"),
                        WorkflowName = Str(run, "name"),
                        RunStartedAt = Date(run, "run_started_at") ?? Date(run, "created_at"),
                        Commit = Str(run, "head_sha"),
                        Branch = Str(run, "head_branch"),
                        PullRequest = FirstPullRequest(run)
                    };
                }
            case "taskRun":
                {
                    var job = root.TryGetProperty("workflow_job", out var wj) && wj.ValueKind == JsonValueKind.Object ? wj : root;
                    return new FactKeys
                    {
                        RunId = Long(job, "run_id"),
                        RunAttempt = Int(job, "run_attempt"),
                        WorkflowName = Str(job, "workflow_name"),
                        JobId = Long(job, "id"),
                        StepName = Str(job, "name"),
                        StepStartedAt = Date(job, "started_at"),
                        StepCompletedAt = Date(job, "completed_at"),
                        Commit = Str(job, "head_sha"),
                        Branch = Str(job, "head_branch")
                    };
                }
            case GitHubEventNormalizer.BuildMetricsSubjectType:
                {
                    // Webhook: { check_run: {...} } whose output summary carries the convention block.
                    var check = root.TryGetProperty("check_run", out var cr) && cr.ValueKind == JsonValueKind.Object ? cr : root;
                    var report = BuildMetricsConvention.TryParse(Path(check, "output", "summary"));
                    if (report is null)
                    {
                        return FactKeys.None;
                    }
                    return new FactKeys
                    {
                        RunId = report.RunId,
                        RunAttempt = report.RunAttempt,
                        StepName = report.Step,
                        StepStartedAt = Date(check, "started_at"),
                        StepCompletedAt = Date(check, "completed_at"),
                        Commit = Str(check, "head_sha"),
                        Branch = Path(check, "check_suite", "head_branch"),
                        Metrics = report.Metrics
                    };
                }
            case "change":
                {
                    var pr = root.TryGetProperty("pull_request", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
                    if (pr.ValueKind != JsonValueKind.Object)
                    {
                        return FactKeys.None;
                    }
                    var merged = pr.TryGetProperty("merged", out var m) && m.ValueKind == JsonValueKind.True;
                    return new FactKeys
                    {
                        PullRequest = Int(pr, "number"),
                        Commit = merged ? Str(pr, "merge_commit_sha") : Path(pr, "head", "sha"),
                        Branch = Path(pr, "head", "ref")
                    };
                }
            default:
                return FactKeys.None;
        }
    }

    /// <summary>Octopus deployment step facts (#82) carry their step name and times in the compact payload.</summary>
    private static FactKeys OctopusStep(JsonElement root) => new()
    {
        StepName = Str(root, "stepName"),
        StepStartedAt = Date(root, "stepStartedAt"),
        StepCompletedAt = Date(root, "stepCompletedAt"),
        StepNumber = Int(root, "stepNumber"),
        StepWarning = root.TryGetProperty("warning", out var w) && w.ValueKind is JsonValueKind.True or JsonValueKind.False ? w.GetBoolean() : null
    };

    private static FactKeys Azure(JsonElement root)
    {
        // Event Grid item: data.resourceUri. Resource Graph change: properties.targetResourceId or targetResourceId.
        var resourceId = Path(root, "data", "resourceUri")
            ?? Path(root, "properties", "targetResourceId")
            ?? Str(root, "targetResourceId")
            ?? Str(root, "subject");
        if (resourceId is not null)
        {
            return new FactKeys { ResourceId = resourceId, ResourceGroup = AzureEventNormalizer.ExtractResourceGroup(resourceId) };
        }
        // Container App revision facts carry the workload snapshot, whose resource group the platform's rules may match on.
        return Str(root, "ResourceGroup") is { Length: > 0 } group ? new FactKeys { ResourceGroup = group } : FactKeys.None;
    }

    private static int? FirstPullRequest(JsonElement run)
    {
        if (run.TryGetProperty("pull_requests", out var prs) && prs.ValueKind == JsonValueKind.Array)
        {
            foreach (var pr in prs.EnumerateArray())
            {
                if (Int(pr, "number") is { } n)
                {
                    return n;
                }
            }
        }
        return null;
    }

    private static string? Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Path(JsonElement el, string first, string second)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(first, out var inner) ? Str(inner, second) : null;

    private static long? Long(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static int? Int(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static DateTimeOffset? Date(JsonElement el, string name)
        => Str(el, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.ToUniversalTime() : null;
}
