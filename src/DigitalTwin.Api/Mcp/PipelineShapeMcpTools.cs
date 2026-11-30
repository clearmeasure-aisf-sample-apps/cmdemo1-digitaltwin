using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using DigitalTwin.Application.Pipelines;
using ModelContextProtocol.Server;

namespace DigitalTwin.Api.Mcp;

/// <summary>Each system's discovered delivery pipeline and its drift from the approved baseline (#80).</summary>
[McpServerToolType]
public sealed class PipelineShapeMcpTools(PipelineShapeService shapes)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [McpServerTool(Name = "get_pipeline_shape", Title = "Get Pipeline Shape", ReadOnly = true, Idempotent = true)]
    [Description("A system's delivery pipeline as discovered from its real tools: build workflows and their steps (which is the integration build), release projects with environments in promotion order, which environments need a sign-off, whether releases enter each automatically, and the deployment process steps per environment. Also the approved baseline and recent shape changes. Omit system for a summary of every system.")]
    public string GetPipelineShape([Description("System id from list_systems (e.g. cmdemo1). Omit for every system.")] string? system = null)
        => string.IsNullOrWhiteSpace(system)
            ? JsonSerializer.Serialize(shapes.List(), JsonOptions)
            : shapes.Get(system) is { } view
                ? JsonSerializer.Serialize(view, JsonOptions)
                : JsonSerializer.Serialize(new { error = $"No mirrored system '{system}'. Call list_systems for the ids." }, JsonOptions);

    [McpServerTool(Name = "get_pipeline_drift", Title = "Get Pipeline Drift", ReadOnly = true, Idempotent = true)]
    [Description("How a system's delivery pipeline differs from its approved baseline, most severe first: a sign-off gate removed, an environment skipped in promotion order, a phase made automatic, a build or deployment step removed or rescoped, the integration build changed, plus additions. Empty when the pipeline matches its baseline.")]
    public string GetPipelineDrift([Description("System id from list_systems (e.g. cmdemo1)")] string system)
        => shapes.Get(system) is { } view
            ? JsonSerializer.Serialize(new { view.SystemId, view.Baseline, current = view.Current?.Fingerprint, view.Drift, view.Notes }, JsonOptions)
            : JsonSerializer.Serialize(new { error = $"No mirrored system '{system}'. Call list_systems for the ids." }, JsonOptions);
}
