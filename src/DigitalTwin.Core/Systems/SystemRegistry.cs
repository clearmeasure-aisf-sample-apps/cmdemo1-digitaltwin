using DigitalTwin.Core.Hierarchy;

namespace DigitalTwin.Core.Systems;

/// <summary>
/// The systems the twin mirrors, each described by its own <see cref="PlatformDefinition"/>. Ownership is exclusive: a GitHub repository,
/// an Octopus instance + space or an Azure subscription + resource group belongs to at most one system, so routing is never ambiguous.
/// The twin's own repository and observer pipeline are platform-level (ADR-002) and are allowed in every definition.
/// </summary>
public sealed class SystemRegistry
{
    private readonly Dictionary<string, PlatformDefinition> _byId;
    private readonly Dictionary<string, PlatformDefinition> _byRepository;
    private readonly Dictionary<string, PlatformDefinition> _byOrgProject;
    private readonly Dictionary<string, PlatformDefinition> _byOctopusSpace;
    private readonly Dictionary<string, PlatformDefinition> _byAzureScope;
    private readonly Dictionary<string, PlatformDefinition> _byPipeline;
    private readonly HashSet<string> _twinRepositories;
    private readonly HashSet<string> _declaredPipelines;
    private readonly HashSet<string> _twinPipelines;

    public SystemRegistry(IEnumerable<PlatformDefinition> systems)
    {
        ArgumentNullException.ThrowIfNull(systems);
        Systems = systems.ToList();
        if (Systems.Count == 0)
        {
            throw new InvalidOperationException("Invalid system registry: at least one system is required");
        }

        var errors = new List<string>();
        _byId = new Dictionary<string, PlatformDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var system in Systems)
        {
            if (!_byId.TryAdd(system.SystemSlug, system))
            {
                errors.Add($"system id '{system.SystemSlug}' is duplicated");
            }
        }
        _twinRepositories = Systems.Select(s => RepositoryKey(s.GitHub.Org, s.GitHub.TwinRepository)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _twinPipelines = Systems.SelectMany(s => s.Pipelines.Where(p => p.IsTwinObserver).Select(p => p.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _byRepository = Claim(
            Systems.SelectMany(s => s.GitHub.ObservedRepositories.Append(s.GitHub.SystemRepository)
                .Select(r => RepositoryKey(s.GitHub.Org, r))
                .Where(key => !_twinRepositories.Contains(key))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(key => (key, s))),
            "GitHub repository", errors);
        _byOrgProject = Claim(
            Systems.Where(s => s.GitHub.WorkItemsProjectNumber > 0)
                .Select(s => (OrgProjectKey(s.GitHub.Org, s.GitHub.WorkItemsProjectNumber), s)),
            "GitHub project board", errors);
        _byOctopusSpace = Claim(Systems.Select(s => (OctopusKey(s.Octopus.Url, s.Octopus.SpaceId), s)), "Octopus instance and space", errors);
        _byAzureScope = Claim(
            Systems.SelectMany(s => s.Azure.ResourceGroups.Select(rg => (AzureKey(s.Azure.SubscriptionId, rg), s))),
            "Azure subscription and resource group", errors);

        _declaredPipelines = Systems.SelectMany(s => s.Pipelines.Select(p => p.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // A pipeline id may repeat across systems (both could call one "api"); only single-owner ids route facts that carry nothing else.
        _byPipeline = Systems
            .SelectMany(s => s.Pipelines.Where(p => !p.IsTwinObserver).Select(p => (p.Id, System: s)))
            .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(x => x.System.SystemSlug).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().System, StringComparer.OrdinalIgnoreCase);

        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid system registry: " + string.Join("; ", errors));
        }
    }

    /// <summary>Every mirrored system, in configuration order.</summary>
    public IReadOnlyList<PlatformDefinition> Systems { get; }

    /// <summary>The first configured system: what single-system code paths observe until they take a system explicitly.</summary>
    public PlatformDefinition Primary => Systems[0];

    public PlatformDefinition? Find(string? systemId)
        => !string.IsNullOrWhiteSpace(systemId) && _byId.TryGetValue(systemId, out var system) ? system : null;

    public PlatformDefinition? FindByRepository(string org, string repository)
        => _byRepository.TryGetValue(RepositoryKey(org, repository), out var system) ? system : null;

    public PlatformDefinition? FindByProjectBoard(string org, int projectNumber)
        => _byOrgProject.TryGetValue(OrgProjectKey(org, projectNumber), out var system) ? system : null;

    public PlatformDefinition? FindByOctopusSpace(string serverUrl, string spaceId)
        => _byOctopusSpace.TryGetValue(OctopusKey(serverUrl, spaceId), out var system) ? system : null;

    public PlatformDefinition? FindByAzureScope(string subscriptionId, string resourceGroup)
        => _byAzureScope.TryGetValue(AzureKey(subscriptionId, resourceGroup), out var system) ? system : null;

    /// <summary>The one system that declares <paramref name="pipelineId"/>, or null when none or several do.</summary>
    public PlatformDefinition? FindBySinglePipelineOwner(string? pipelineId)
        => !string.IsNullOrWhiteSpace(pipelineId) && _byPipeline.TryGetValue(pipelineId, out var system) ? system : null;

    /// <summary>Whether any system declares <paramref name="pipelineId"/>.</summary>
    public bool IsDeclaredPipeline(string? pipelineId) => !string.IsNullOrWhiteSpace(pipelineId) && _declaredPipelines.Contains(pipelineId);

    public bool IsTwinRepository(string org, string repository) => _twinRepositories.Contains(RepositoryKey(org, repository));

    public bool IsTwinPipeline(string? pipelineId) => !string.IsNullOrWhiteSpace(pipelineId) && _twinPipelines.Contains(pipelineId);

    private static Dictionary<string, PlatformDefinition> Claim(
        IEnumerable<(string Key, PlatformDefinition System)> claims, string what, List<string> errors)
    {
        var owners = new Dictionary<string, PlatformDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, system) in claims)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }
            if (owners.TryGetValue(key, out var owner))
            {
                errors.Add(string.Equals(owner.SystemSlug, system.SystemSlug, StringComparison.OrdinalIgnoreCase)
                    ? $"{what} '{key}' is listed twice in system '{system.SystemSlug}'"
                    : $"{what} '{key}' is claimed by both '{owner.SystemSlug}' and '{system.SystemSlug}'");
                continue;
            }
            owners[key] = system;
        }
        return owners;
    }

    internal static string RepositoryKey(string org, string repository) => $"{org}/{repository}";

    private static string OrgProjectKey(string org, int number) => $"{org}#project{number}";

    internal static string OctopusKey(string serverUrl, string spaceId) => $"{serverUrl.TrimEnd('/')}/{spaceId}";

    internal static string AzureKey(string subscriptionId, string resourceGroup) => $"{subscriptionId}/{resourceGroup}";
}
