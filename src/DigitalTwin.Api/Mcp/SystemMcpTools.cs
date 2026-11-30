using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using DigitalTwin.Application.Services;
using ModelContextProtocol.Server;

namespace DigitalTwin.Api.Mcp;

/// <summary>Multi-system questions (#79): which systems the twin mirrors, what happened in one of them, and what no system claims.</summary>
[McpServerToolType]
public sealed class SystemMcpTools(SystemQueryService systems, TimeProvider clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [McpServerTool(Name = "list_systems", Title = "List Mirrored Systems", ReadOnly = true, Idempotent = true)]
    [Description("List every system the digital twin mirrors (the platform view): each system's id, repositories, pipelines, Octopus instance and space, Azure scope, delivery stages, latest production version per deployable and event count in the last 24 hours, plus counts of the twin's own events and of unrecognized events.")]
    public async Task<string> ListSystemsAsync(CancellationToken ct = default)
        => JsonSerializer.Serialize(await systems.ListSystemsAsync(ct), JsonOptions);

    [McpServerTool(Name = "get_system_events", Title = "Get Events for a System", ReadOnly = true, Idempotent = true)]
    [Description("What changed in a system: its journal events, newest first, with repository, pipeline, stage and outcome. Pass a system id from list_systems; omit it for the platform-level answer, which groups events by system. Use stage (e.g. prod) to ask 'what changed in Prod today'.")]
    public async Task<string> GetSystemEventsAsync(
        [Description("System id from list_systems (e.g. cmdemo1). Omit for every system, grouped.")] string? system = null,
        [Description("Look back this many hours (default 24)")] int sinceHours = 24,
        [Description("Only events in this delivery stage (e.g. tdd, uat, prod)")] string? stage = null,
        [Description("Maximum events (per system when grouped), 1-500, default 50")] int limit = 50,
        CancellationToken ct = default)
    {
        var since = clock.GetUtcNow().AddHours(-Math.Clamp(sinceHours, 1, 24 * 90));
        if (string.IsNullOrWhiteSpace(system))
        {
            return JsonSerializer.Serialize(await systems.GetPlatformEventsAsync(since, stage, limit, ct), JsonOptions);
        }
        return await systems.GetSystemEventsAsync(system, since, stage, limit, ct) is { } events
            ? JsonSerializer.Serialize(events, JsonOptions)
            : JsonSerializer.Serialize(new { error = $"No mirrored system '{system}'. Call list_systems for the ids." }, JsonOptions);
    }

    [McpServerTool(Name = "get_unrecognized_events", Title = "Get Unrecognized Events", ReadOnly = true, Idempotent = true)]
    [Description("Events from a repository, Octopus space or Azure scope that no mirrored system claims, with their source, time and the locator that did not match. They are kept, never dropped; a steady stream usually means a system or connector is missing from the twin's configuration.")]
    public async Task<string> GetUnrecognizedEventsAsync(
        [Description("Look back this many hours (default 168 = 7 days)")] int sinceHours = 168,
        [Description("Maximum events, 1-500, default 100")] int limit = 100,
        CancellationToken ct = default)
        => JsonSerializer.Serialize(await systems.GetUnrecognizedEventsAsync(clock.GetUtcNow().AddHours(-Math.Clamp(sinceHours, 1, 24 * 90)), limit, ct), JsonOptions);
}
