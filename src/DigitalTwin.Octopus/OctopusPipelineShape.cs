using System.Text.Json;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Ports;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Octopus;

/// <summary>Pure parsing of Octopus projects, lifecycles, environments and deployment processes into release project shapes.</summary>
public static class OctopusShapeParser
{
    public const string SourceName = "octopus";

    /// <param name="processes">Deployment process JSON by process id; a missing entry means the process could not be read.</param>
    public static PipelineShapeFragment Parse(string projectsJson, string lifecyclesJson, string environmentsJson, IReadOnlyDictionary<string, string> processes, IReadOnlyCollection<string> projectSlugs)
    {
        ArgumentNullException.ThrowIfNull(processes);
        ArgumentNullException.ThrowIfNull(projectSlugs);
        try
        {
            using var projectsDoc = JsonDocument.Parse(projectsJson);
            using var lifecyclesDoc = JsonDocument.Parse(lifecyclesJson);
            using var environmentsDoc = JsonDocument.Parse(environmentsJson);

            var environments = Items(environmentsDoc.RootElement)
                .Select(e => (Id: Str(e, "Id") ?? "", Name: Str(e, "Name") ?? "", Order: Int(e, "SortOrder") ?? int.MaxValue))
                .Where(e => e.Id.Length > 0)
                .DistinctBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
                .OrderBy(e => e.Order).ThenBy(e => e.Name, StringComparer.Ordinal)
                .ToList();
            var envName = environments.ToDictionary(e => e.Id, e => e.Name, StringComparer.OrdinalIgnoreCase);
            var lifecycles = Items(lifecyclesDoc.RootElement).Where(l => Str(l, "Id") is not null).DistinctBy(l => Str(l, "Id"), StringComparer.OrdinalIgnoreCase).ToDictionary(l => Str(l, "Id")!, l => l.Clone(), StringComparer.OrdinalIgnoreCase);

            var notes = new List<string>();
            var projects = new List<ProjectShape>();
            var wanted = new HashSet<string>(projectSlugs, StringComparer.OrdinalIgnoreCase);
            foreach (var project in Items(projectsDoc.RootElement))
            {
                var slug = Str(project, "Slug") ?? Str(project, "Name");
                if (slug is null || !wanted.Contains(slug) || Bool(project, "IsDisabled"))
                {
                    continue;
                }
                var lifecycleId = Str(project, "LifecycleId") ?? "";
                var phases = lifecycles.TryGetValue(lifecycleId, out var lifecycle)
                    ? Phases(lifecycle, envName, environments.Select(e => e.Name).ToList())
                    : [];
                var lifecycleName = lifecycle.ValueKind == JsonValueKind.Object ? Str(lifecycle, "Name") ?? lifecycleId : lifecycleId;
                var processId = Str(project, "DeploymentProcessId");
                IReadOnlyList<DeploymentStepShape> steps = [];
                if (processId is not null && processes.TryGetValue(processId, out var processJson))
                {
                    steps = Steps(processJson, envName);
                }
                else
                {
                    notes.Add($"Deployment process for {slug} could not be read");
                }
                projects.Add(new ProjectShape(slug, lifecycleName, phases, steps));
            }
            return new PipelineShapeFragment(SourceName, notes.Count == 0, [], projects, [.. environments.Select(e => e.Name)], notes);
        }
        catch (JsonException ex)
        {
            return PipelineShapeFragment.Unavailable(SourceName, $"Octopus response was not valid JSON: {ex.Message}");
        }
    }

    private static List<LifecyclePhase> Phases(JsonElement lifecycle, Dictionary<string, string> envName, List<string> allEnvironments)
    {
        var phases = new List<LifecyclePhase>();
        if (lifecycle.TryGetProperty("Phases", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var phase in arr.EnumerateArray())
            {
                var automatic = Ids(phase, "AutomaticDeploymentTargets");
                var optional = Ids(phase, "OptionalDeploymentTargets");
                var envs = automatic.Concat(optional).Select(id => envName.TryGetValue(id, out var n) ? n : id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                phases.Add(new LifecyclePhase(Str(phase, "Name") ?? string.Join("/", envs), envs, automatic.Count > 0 && optional.Count == 0, Bool(phase, "IsOptionalPhase")));
            }
        }
        // A lifecycle without phases (Octopus' default) deploys to every environment in order, each by hand.
        return phases.Count > 0 ? phases : [.. allEnvironments.Select(e => new LifecyclePhase(e, [e], false, false))];
    }

    private static List<DeploymentStepShape> Steps(string processJson, Dictionary<string, string> envName)
    {
        using var doc = JsonDocument.Parse(processJson);
        var steps = new List<DeploymentStepShape>();
        if (!doc.RootElement.TryGetProperty("Steps", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return steps;
        }
        foreach (var step in arr.EnumerateArray())
        {
            var condition = Str(step, "Condition") ?? "Success";
            if (!step.TryGetProperty("Actions", out var actions) || actions.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var action in actions.EnumerateArray())
            {
                var name = Str(action, "Name") ?? Str(step, "Name") ?? "step";
                var type = Str(action, "ActionType") ?? "";
                steps.Add(new DeploymentStepShape(
                    name,
                    type,
                    DeploymentStepKinds.Classify(name, type, condition),
                    condition,
                    [.. Ids(action, "Environments").Select(id => envName.TryGetValue(id, out var n) ? n : id)],
                    [.. Ids(action, "ExcludedEnvironments").Select(id => envName.TryGetValue(id, out var n) ? n : id)],
                    Bool(action, "IsDisabled")));
            }
        }
        return steps;
    }

    private static List<JsonElement> Items(JsonElement root)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Items", out var items) && items.ValueKind == JsonValueKind.Array
            ? [.. items.EnumerateArray()]
            : root.ValueKind == JsonValueKind.Array ? [.. root.EnumerateArray()] : [];

    private static List<string> Ids(JsonElement el, string name)
        => el.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
            ? [.. arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)]
            : [];

    private static string? Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static bool Bool(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

/// <summary>Reads a system's release projects from its Octopus space (read-only).</summary>
public sealed class OctopusPipelineShapeSource(IHttpClientFactory httpClientFactory, IOptions<OctopusOptions> options) : IPipelineShapeSource
{
    public string Name => OctopusShapeParser.SourceName;

    public async Task<PipelineShapeFragment> DiscoverAsync(PlatformDefinition system, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(system);
        var opts = options.Value;
        if (string.IsNullOrWhiteSpace(opts.ApiKey))
        {
            return PipelineShapeFragment.Unavailable(Name, "OCTOPUS_API_KEY not configured");
        }
        if (string.IsNullOrWhiteSpace(system.Octopus.SpaceId))
        {
            return PipelineShapeFragment.Unavailable(Name, "No Octopus space declared");
        }
        if (!string.Equals(system.Octopus.Url.TrimEnd('/'), opts.Url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            // Per-instance credentials arrive with #78 slice 2; until then only the configured instance is read.
            return PipelineShapeFragment.Unavailable(Name, $"Octopus instance {system.Octopus.Url} has no configured connector yet");
        }
        try
        {
            using var client = httpClientFactory.CreateClient("octopus");
            client.BaseAddress = new Uri(opts.Url.TrimEnd('/'));
            client.DefaultRequestHeaders.Add("X-Octopus-ApiKey", opts.ApiKey);
            var space = system.Octopus.SpaceId;
            var slugs = ProjectSlugs(system);
            var projects = await GetAsync(client, $"/api/{space}/projects?take=1000", ct);
            var lifecycles = await GetAsync(client, $"/api/{space}/lifecycles?take=1000", ct);
            var environments = await GetAsync(client, $"/api/{space}/environments?take=1000", ct);
            var processes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var doc = JsonDocument.Parse(projects))
            {
                var items = doc.RootElement.TryGetProperty("Items", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : [];
                foreach (var p in items)
                {
                    var slug = p.TryGetProperty("Slug", out var s) ? s.GetString() : null;
                    var processId = p.TryGetProperty("DeploymentProcessId", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    if (slug is not null && processId is not null && slugs.Contains(slug))
                    {
                        using var resp = await client.GetAsync($"/api/{space}/deploymentprocesses/{processId}", ct);
                        if (resp.IsSuccessStatusCode)
                        {
                            processes[processId] = await resp.Content.ReadAsStringAsync(ct);
                        }
                    }
                }
            }
            return OctopusShapeParser.Parse(projects, lifecycles, environments, processes, slugs);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return PipelineShapeFragment.Unavailable(Name, $"Octopus unavailable: {ex.Message}");
        }
    }

    /// <summary>Projects the system declares, except the twin's own (ADR-002).</summary>
    public static HashSet<string> ProjectSlugs(PlatformDefinition system)
    {
        ArgumentNullException.ThrowIfNull(system);
        var twin = system.Pipelines.Where(p => p.IsTwinObserver).Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return system.OctopusProjectPipelines.Where(kv => !twin.Contains(kv.Value)).Select(kv => kv.Key)
            .Concat(system.Pipelines.Where(p => !p.IsTwinObserver && !p.IsRetired && !string.IsNullOrWhiteSpace(p.OctopusProjectSlug)).Select(p => p.OctopusProjectSlug!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<string> GetAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var resp = await client.GetAsync(path, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }
}
