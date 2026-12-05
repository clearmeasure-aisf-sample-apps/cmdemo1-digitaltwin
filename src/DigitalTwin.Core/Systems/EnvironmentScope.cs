using System.Text.Json;
using System.Text.Json.Nodes;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Projections;

namespace DigitalTwin.Core.Systems;

/// <summary>
/// The deployment stage a twin instance mirrors (ADR-052). The tdd twin mirrors tdd, the uat twin uat and the prod twin prod:
/// an instance keeps facts and state of its own stage, drops those of the other delivery stages, and keeps everything that
/// belongs to no stage (work items, PRs, builds, release candidates, Octopus releases, configuration changes), because those
/// feed every stage. Unscoped (no stage configured) keeps everything, which is the platform-wide view and the default.
/// <para>
/// Applied to poller observations before capture (so out-of-scope state is never stored) and to every normalized event before
/// it reaches the journal and read models (webhooks, and replays of raw events captured before the scope existed).
/// </para>
/// </summary>
public sealed class EnvironmentScope
{
    /// <summary>Stage names that mean "not a delivery stage": shared infrastructure and the twin itself.</summary>
    private static readonly string[] StagelessNameList = ["", "shared", "twin", "platform-twin", "platform"];
    private static readonly HashSet<string> StagelessNames = StagelessNameList.ToHashSet(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _otherStages;
    private readonly HashSet<string> _resourceGroups;

    public static EnvironmentScope Platform { get; } = new(null, PlatformDefinition.Default);

    private EnvironmentScope(string? stage, PlatformDefinition platform)
    {
        Stage = string.IsNullOrWhiteSpace(stage) ? null : stage.Trim().ToLowerInvariant();
        _otherStages = platform.Stages.Select(s => s.Name)
            .Where(n => !string.Equals(n, Stage, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _resourceGroups = platform.Stages.Where(s => string.Equals(s.Name, Stage, StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => s.ResourceGroup.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The mirrored stage (lower case), or null for the platform-wide view.</summary>
    public string? Stage { get; }

    public bool IsScoped => Stage is not null;

    public static EnvironmentScope For(string? stage, PlatformDefinition? platform)
    {
        var definition = platform ?? PlatformDefinition.Default;
        if (string.IsNullOrWhiteSpace(stage))
        {
            return Platform;
        }
        if (!definition.Stages.Any(s => string.Equals(s.Name, stage.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Twin:MirrorStage '{stage}' is not a stage of {definition.SystemSlug} ({string.Join(", ", definition.Stages.Select(s => s.Name))}).");
        }
        return new EnvironmentScope(stage, definition);
    }

    /// <summary>
    /// True when a fact of <paramref name="stageName"/> belongs to this instance. Pool slots (pool, pool-3) are pre-tdd
    /// environments and belong to the tdd mirror. Unknown names are kept: only known other stages are dropped.
    /// </summary>
    public bool IncludesStage(string? stageName)
    {
        if (Stage is null || stageName is null || StagelessNames.Contains(stageName.Trim()))
        {
            return true;
        }
        var name = stageName.Trim();
        if (string.Equals(name, Stage, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (name.StartsWith("pool", StringComparison.OrdinalIgnoreCase))
        {
            return Stage == "tdd";
        }
        return !_otherStages.Contains(name);
    }

    /// <summary>
    /// An item with a stage follows <see cref="IncludesStage"/>. A stageless item that sits in a resource group (shared
    /// Azure infrastructure) is kept only when the group hosts this stage; other stageless items are kept.
    /// </summary>
    public bool IncludesItem(string? stageName, string? resourceGroup)
    {
        if (Stage is null)
        {
            return true;
        }
        var stageless = stageName is null || StagelessNames.Contains(stageName.Trim());
        if (stageless && string.Equals(stageName?.Trim(), "shared", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(resourceGroup))
        {
            return _resourceGroups.Contains(resourceGroup.Trim());
        }
        return IncludesStage(stageName);
    }

    /// <summary>Keeps the items of a state observation that belong to this instance.</summary>
    public IEnumerable<T> Filter<T>(IEnumerable<T> items) where T : class
    {
        if (Stage is null)
        {
            return items;
        }
        return items.Where(i => IncludesNode(JsonSerializer.SerializeToNode(i, i.GetType(), IntakeJson.Options)));
    }

    /// <summary>
    /// Drops events of other stages and narrows complete-set state observations to this instance's items (in place: the
    /// events are freshly normalized and belong to the caller). Returns the events to keep.
    /// </summary>
    public IReadOnlyList<ObservedEvent> Apply(IReadOnlyList<ObservedEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (Stage is null)
        {
            return events;
        }
        var kept = new List<ObservedEvent>(events.Count);
        foreach (var e in events)
        {
            if (!IncludesStage(e.StageName))
            {
                continue;
            }
            if (StateObservations.IsStateEvent(e) && !ScopeStatePayload(e))
            {
                continue;
            }
            kept.Add(e);
        }
        return kept;
    }

    private bool ScopeStatePayload(ObservedEvent e)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(e.PayloadJson);
        }
        catch (JsonException)
        {
            return true;
        }
        switch (node)
        {
            case JsonArray array:
                var keep = array.Where(IncludesNode).Select(n => n?.DeepClone()).ToList();
                if (keep.Count != array.Count)
                {
                    e.PayloadJson = new JsonArray([.. keep]).ToJsonString();
                }
                return true;
            case JsonObject:
                return IncludesNode(node);
            default:
                return true;
        }
    }

    private bool IncludesNode(JsonNode? node)
    {
        if (node is not JsonObject obj)
        {
            return true;
        }
        return IncludesItem(Text(obj, "stageName"), Text(obj, "resourceGroup"));
    }

    private static string? Text(JsonObject obj, string name)
        => obj.TryGetPropertyValue(name, out var value) && value is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
