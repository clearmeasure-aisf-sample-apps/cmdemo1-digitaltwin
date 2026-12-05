using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DigitalTwin.Core.Pipelines;

/// <summary>Kinds of deployment process steps, from the action type, run condition and name.</summary>
public static class DeploymentStepKinds
{
    public const string SignOffGate = "signOffGate";
    public const string RestorePoint = "restorePoint";
    public const string SchemaMigration = "schemaMigration";
    public const string DeployRevision = "deployRevision";
    public const string HealthCheck = "healthCheck";
    public const string AcceptanceTests = "acceptanceTests";
    public const string SmokeTests = "smokeTests";
    public const string Rollback = "rollback";
    public const string Other = "other";

    public static string Classify(string name, string? actionType, string? condition)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (string.Equals(actionType, "Octopus.Manual", StringComparison.OrdinalIgnoreCase))
        {
            return SignOffGate;
        }
        if (string.Equals(condition, "Failure", StringComparison.OrdinalIgnoreCase))
        {
            return Rollback;
        }
        return name switch
        {
            _ when Has(name, "sign-off") || Has(name, "signoff") || Has(name, "approval") => SignOffGate,
            _ when Has(name, "revert") || Has(name, "rollback") || Has(name, "roll back") => Rollback,
            _ when Has(name, "restore point") => RestorePoint,
            _ when Has(name, "migrat") => SchemaMigration,
            _ when Has(name, "acceptance") => AcceptanceTests,
            _ when Has(name, "smoke") => SmokeTests,
            _ when Has(name, "verify") || Has(name, "health") => HealthCheck,
            _ when Has(name, "deployable") || Has(name, "deploy") || Has(name, "revision") => DeployRevision,
            _ => Other
        };
    }

    private static bool Has(string name, string part) => name.Contains(part, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A build workflow as it last ran on the default branch: its jobs are the build's steps (matrix shards collapsed).</summary>
public sealed record BuildShape(string Repository, string Workflow, string Path, IReadOnlyList<string> Jobs, bool IsIntegrationBuild);

/// <summary>One lifecycle phase: the environments it deploys to and whether a release enters it automatically.</summary>
public sealed record LifecyclePhase(string Name, IReadOnlyList<string> Environments, bool Automatic, bool Optional);

/// <summary>One deployment process step. Empty <see cref="Environments"/> means every lifecycle environment except <see cref="ExcludedEnvironments"/>.</summary>
public sealed record DeploymentStepShape(
    string Name,
    string ActionType,
    string Kind,
    string Condition,
    IReadOnlyList<string> Environments,
    IReadOnlyList<string> ExcludedEnvironments,
    bool Disabled);

/// <summary>One release project: its lifecycle (promotion order and gates) and its deployment process.</summary>
public sealed record ProjectShape(string Slug, string Lifecycle, IReadOnlyList<LifecyclePhase> Phases, IReadOnlyList<DeploymentStepShape> Steps)
{
    /// <summary>Environments in promotion order.</summary>
    public IReadOnlyList<string> PromotionOrder => [.. Phases.SelectMany(p => p.Environments).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Environments a step runs in.</summary>
    public IReadOnlyList<string> EnvironmentsOf(DeploymentStepShape step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step.Environments.Count > 0
            ? step.Environments
            : [.. PromotionOrder.Where(e => !step.ExcludedEnvironments.Contains(e, StringComparer.OrdinalIgnoreCase))];
    }

    /// <summary>Environments a deployment can only enter after an enabled sign-off gate step.</summary>
    public IReadOnlyList<string> GatedEnvironments
        => [.. Steps.Where(s => s.Kind == DeploymentStepKinds.SignOffGate && !s.Disabled).SelectMany(EnvironmentsOf).Distinct(StringComparer.OrdinalIgnoreCase)];
}

/// <summary>The Azure resources one environment runs on (#80 slice 3), each as <c>type/name</c> in lower case, sorted.</summary>
public sealed record EnvironmentResources(string Environment, IReadOnlyList<string> Resources);

/// <summary>What one discovery source found for a system. <see cref="Complete"/> is false when the source could not read everything.</summary>
public sealed record PipelineShapeFragment(
    string Source,
    bool Complete,
    IReadOnlyList<BuildShape> Builds,
    IReadOnlyList<ProjectShape> Projects,
    IReadOnlyList<string> Environments,
    IReadOnlyList<string> Notes)
{
    /// <summary>Infrastructure per environment; only the Azure source fills it.</summary>
    public IReadOnlyList<EnvironmentResources> Resources { get; init; } = [];

    public static PipelineShapeFragment Unavailable(string source, string note) => new(source, false, [], [], [], [note]);
}

/// <summary>
/// A system's discovered delivery pipeline: builds and their steps, release projects with promotion order, gates and deployment
/// steps, and environments in order. Canonically ordered; <see cref="Fingerprint"/> is the same for the same infrastructure.
/// </summary>
public sealed record PipelineShape(
    string SystemId,
    DateTimeOffset DiscoveredAt,
    IReadOnlyList<BuildShape> Builds,
    IReadOnlyList<ProjectShape> Projects,
    IReadOnlyList<string> Environments,
    string Fingerprint)
{
    private static readonly JsonSerializerOptions FingerprintJson = new(JsonSerializerDefaults.Web);

    /// <summary>Azure resources per environment (#80 slice 3). Empty when no Azure source read them.</summary>
    [JsonInclude]
    public IReadOnlyList<EnvironmentResources> Infrastructure { get; private init; } = [];

    public static PipelineShape Create(
        string systemId,
        DateTimeOffset discoveredAt,
        IEnumerable<BuildShape> builds,
        IEnumerable<ProjectShape> projects,
        IEnumerable<string> environments,
        IEnumerable<EnvironmentResources>? infrastructure = null)
    {
        var b = builds
            .Select(x => x with { Jobs = [.. x.Jobs.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)] })
            .OrderBy(x => x.Repository, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Workflow, StringComparer.Ordinal)
            .ToList();
        var p = projects
            .Select(x => x with
            {
                Steps = [.. x.Steps.Select(s => s with
                {
                    Environments = [.. s.Environments.Order(StringComparer.OrdinalIgnoreCase)],
                    ExcludedEnvironments = [.. s.ExcludedEnvironments.Order(StringComparer.OrdinalIgnoreCase)]
                })]
            })
            .OrderBy(x => x.Slug, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var e = environments.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var i = CanonicalInfrastructure(infrastructure);
        // Without infrastructure the canonical form is unchanged, so fingerprints from before #80 slice 3 still match.
        var canonical = i.Count == 0
            ? JsonSerializer.Serialize(new { systemId, b, p, e }, FingerprintJson)
            : JsonSerializer.Serialize(new { systemId, b, p, e, i }, FingerprintJson);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..16];
        return new PipelineShape(systemId, discoveredAt, b, p, e, fingerprint) { Infrastructure = i };
    }

    private static List<EnvironmentResources> CanonicalInfrastructure(IEnumerable<EnvironmentResources>? infrastructure)
        => [.. (infrastructure ?? [])
            .GroupBy(x => x.Environment, StringComparer.OrdinalIgnoreCase)
            .Select(g => new EnvironmentResources(g.Key, [.. g.SelectMany(x => x.Resources).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)]))
            .Where(x => x.Resources.Count > 0)
            .OrderBy(x => x.Environment, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Environment label as people say it: short names upper-case (TDD, UAT), longer ones capitalized (Prod).</summary>
    public static string Label(string environment)
        => string.IsNullOrEmpty(environment) ? environment
            : environment.Length <= 3 ? environment.ToUpperInvariant()
            : char.ToUpperInvariant(environment[0]) + environment[1..];
}

/// <summary>An approved shape: what the system's pipeline is supposed to look like. Re-approval replaces it.</summary>
public sealed record PipelineBaseline(string SystemId, string ApprovedBy, DateTimeOffset? ApprovedAt, PipelineShape Shape);
