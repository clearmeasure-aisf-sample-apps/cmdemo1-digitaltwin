using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using DigitalTwin.Application.Services;
using ModelContextProtocol.Server;

namespace DigitalTwin.Api.Mcp;

/// <summary>Domain events (#75): what happened, in each system's own language, with the vendor evidence behind it.</summary>
[McpServerToolType]
public sealed class DomainEventMcpTools(DomainEventQueryService domain, TimeProvider clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [McpServerTool(Name = "query_domain_events", Title = "Query Domain Events", ReadOnly = true, Idempotent = true)]
    [Description("What happened, in the system's language: builds succeeded/failed/canceled with their steps, releases created, deployments queued/started/succeeded/failed per stage, sign-off gates, releases promoted between stages, changes delivered to Prod, and unrecognized infrastructure changes. Terminal builds and deployments carry stepCoverage (the pipeline shape's expected steps vs the steps that ran: missing, unexpected, notReached) and their step metrics or step totals. Newest first. Use stage=prod and sinceHours=24 for 'what changed in Prod today'. Each event has an id for explain_domain_event.")]
    public async Task<string> QueryDomainEventsAsync(
        [Description("System id from list_systems (e.g. cmdemo1). Omit for every system.")] string? system = null,
        [Description("Look back this many hours (default 24)")] int sinceHours = 24,
        [Description("Only this delivery stage (e.g. tdd, uat, prod)")] string? stage = null,
        [Description("Only this deployable: its name (e.g. Work Orders UI) or pipeline id (e.g. app-ui)")] string? deployable = null,
        [Description("Only this domain event type (e.g. BuildFailed, ReleasePromoted, RolledOut, ChangeDelivered, StageUnhealthy, WorkItemClosed, UnrecognizedInfrastructureChange)")] string? type = null,
        [Description("Maximum events, 1-500, default 50")] int limit = 50,
        CancellationToken ct = default)
        => JsonSerializer.Serialize(await domain.QueryAsync(Since(sinceHours), system, deployable, stage, type, limit, ct), JsonOptions);

    [McpServerTool(Name = "explain_domain_event", Title = "Explain a Domain Event", ReadOnly = true, Idempotent = true)]
    [Description("The evidence behind one domain event: every journal fact (GitHub, Octopus, Azure) that produced or correlated with it, with source, time, summary, link and the translation rule that applied.")]
    public async Task<string> ExplainDomainEventAsync(
        [Description("Domain event id from query_domain_events (de-...)")] string id,
        [Description("Search this many hours back (default 168 = 7 days)")] int sinceHours = 168,
        CancellationToken ct = default)
        => await domain.ExplainAsync(id, Since(sinceHours), ct) is { } explained
            ? JsonSerializer.Serialize(explained, JsonOptions)
            : JsonSerializer.Serialize(new { error = $"No domain event '{id}' in the last {sinceHours} hours." }, JsonOptions);

    [McpServerTool(Name = "get_unrecognized_changes", Title = "Get Unrecognized Infrastructure Changes", ReadOnly = true, Idempotent = true)]
    [Description("Infrastructure changes in a system that no translation rule explains (e.g. an Azure resource written outside any deployment, an Octopus process edited), naming the resource, actor and time. They are never dropped; each one is either drift or a rule the twin is missing. Also counts facts no system claims.")]
    public async Task<string> GetUnrecognizedChangesAsync(
        [Description("System id from list_systems. Omit for every system.")] string? system = null,
        [Description("Look back this many hours (default 168 = 7 days)")] int sinceHours = 168,
        [Description("Maximum changes, 1-500, default 100")] int limit = 100,
        CancellationToken ct = default)
        => JsonSerializer.Serialize(await domain.GetUnrecognizedAsync(Since(sinceHours), system, limit, ct), JsonOptions);

    private DateTimeOffset Since(int hours) => clock.GetUtcNow().AddHours(-Math.Clamp(hours, 1, 24 * 90));
}
