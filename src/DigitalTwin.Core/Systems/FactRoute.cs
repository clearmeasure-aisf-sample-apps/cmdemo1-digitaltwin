namespace DigitalTwin.Core.Systems;

/// <summary>Where a fact belongs: one mirrored system, the platform itself (the twin), or nowhere known yet.</summary>
public enum FactScope
{
    /// <summary>The fact belongs to a registered system.</summary>
    System,

    /// <summary>The fact is about the twin itself (its repository, pipeline or resources), which sits outside every system (ADR-002).</summary>
    Platform,

    /// <summary>The fact names a repository, Octopus space or Azure scope that no registered system claims. Kept and listed, never dropped.</summary>
    Unrecognized
}

/// <summary>The result of routing one fact. <see cref="Locator"/> is what the router matched on (or failed to), for operators.</summary>
public sealed record FactRoute(FactScope Scope, string? SystemId, string? RepositoryId, string? PipelineId, string? Locator)
{
    public static FactRoute ForSystem(string systemId, string? repositoryId, string? pipelineId, string? locator)
        => new(FactScope.System, systemId, repositoryId, pipelineId, locator);

    public static FactRoute ForPlatform(string? repositoryId, string? pipelineId, string? locator)
        => new(FactScope.Platform, null, repositoryId, pipelineId, locator);

    public static FactRoute Unrecognized(string? repositoryId, string locator)
        => new(FactScope.Unrecognized, null, repositoryId, null, locator);
}
