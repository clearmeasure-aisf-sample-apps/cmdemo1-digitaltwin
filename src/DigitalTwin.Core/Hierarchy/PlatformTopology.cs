namespace DigitalTwin.Core.Hierarchy;

public sealed record PipelineDefinition(
    string Id,
    string Name,
    string Kind,
    string Repository,
    string? DeployableName,
    string? OctopusProjectSlug,
    bool IsRetired,
    bool IsTwinObserver,
    string Description);

public sealed record DeploymentStageDefinition(
    string Name,
    string Tier,
    string HostingBoundary,
    string ResourceGroup,
    int Order,
    bool AutoDeploy,
    bool HasAcceptanceTests,
    bool RequiresRestorePoint,
    bool IsDeclaredOnly = false);

public sealed record HostingBoundaryDefinition(
    string Name,
    string Kind,
    string ResourceGroup,
    string Location,
    string[] HostedStages);
