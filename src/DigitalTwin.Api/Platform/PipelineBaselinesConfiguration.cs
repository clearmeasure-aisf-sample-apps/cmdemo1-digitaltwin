using System.Text.Json;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Api.Platform;

/// <summary>
/// Approved pipeline baselines (#80): <c>Twin:PipelineBaselines:Json</c> or <c>Twin:PipelineBaselines:File</c>, a JSON array of
/// <c>{ systemId, approvedBy, approvedAt, shape }</c> as returned by <c>/api/pipeline-shapes/{system}/baseline-candidate</c>.
/// Fingerprints are recomputed, so a hand-edited baseline is compared by content. An unknown system id stops start-up.
/// </summary>
public static class PipelineBaselinesConfiguration
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static IReadOnlyList<PipelineBaseline> Load(IConfiguration configuration, SystemRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var json = configuration["Twin:PipelineBaselines:Json"];
        if (string.IsNullOrWhiteSpace(json))
        {
            var file = configuration["Twin:PipelineBaselines:File"];
            if (!string.IsNullOrWhiteSpace(file))
            {
                if (!File.Exists(file))
                {
                    throw new InvalidOperationException($"Twin:PipelineBaselines:File '{file}' does not exist (resolved to {Path.GetFullPath(file)}).");
                }
                json = File.ReadAllText(file);
            }
        }
        return string.IsNullOrWhiteSpace(json) ? [] : Parse(json, registry);
    }

    public static IReadOnlyList<PipelineBaseline> Parse(string json, SystemRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var baselines = JsonSerializer.Deserialize<List<PipelineBaseline>>(json, Json)
            ?? throw new InvalidOperationException("Twin:PipelineBaselines must be a JSON array.");
        var unknown = baselines.Where(b => registry.Find(b.SystemId) is null).Select(b => b.SystemId).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException($"Twin:PipelineBaselines names systems the twin does not mirror: {string.Join(", ", unknown)}");
        }
        var shapeless = baselines.Where(b => b.Shape is null).Select(b => b.SystemId).ToList();
        if (shapeless.Count > 0)
        {
            throw new InvalidOperationException($"Twin:PipelineBaselines entries have no shape: {string.Join(", ", shapeless)}");
        }
        return [.. baselines.Select(b => b with
        {
            Shape = PipelineShape.Create(b.SystemId, b.Shape.DiscoveredAt, b.Shape.Builds ?? [], b.Shape.Projects ?? [], b.Shape.Environments ?? [])
        })];
    }
}
