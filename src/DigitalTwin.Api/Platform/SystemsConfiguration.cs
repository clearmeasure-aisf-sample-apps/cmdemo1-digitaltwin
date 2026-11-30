using System.Text.Json;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Api.Platform;

/// <summary>
/// The systems the twin mirrors: <c>Twin:Systems:Json</c> (a JSON array of platform definitions) or <c>Twin:Systems:File</c>
/// (a path to such an array). Without either, the single platform from <see cref="PlatformConfiguration"/> is the only system.
/// </summary>
public static class SystemsConfiguration
{
    public static SystemRegistry Load(IConfiguration configuration)
    {
        var json = configuration["Twin:Systems:Json"];
        if (string.IsNullOrWhiteSpace(json))
        {
            var file = configuration["Twin:Systems:File"];
            if (!string.IsNullOrWhiteSpace(file))
            {
                if (!File.Exists(file))
                {
                    throw new InvalidOperationException($"Twin:Systems:File '{file}' does not exist (resolved to {Path.GetFullPath(file)}).");
                }
                json = File.ReadAllText(file);
            }
        }

        return string.IsNullOrWhiteSpace(json)
            ? new SystemRegistry([PlatformConfiguration.Load(configuration)])
            : new SystemRegistry(ParseSystems(json));
    }

    public static IReadOnlyList<PlatformDefinition> ParseSystems(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Twin:Systems must be a JSON array of platform definitions, one per mirrored system.");
        }
        return doc.RootElement.EnumerateArray().Select(element => PlatformDefinition.FromJson(element.GetRawText())).ToList();
    }
}
