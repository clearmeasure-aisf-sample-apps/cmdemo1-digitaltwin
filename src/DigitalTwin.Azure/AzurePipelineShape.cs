using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Ports;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Azure;

/// <summary>
/// Turns a Resource Graph result (<c>name</c>, <c>type</c>, <c>resourceGroup</c> rows) into infrastructure per environment, using
/// the system's own <c>azureStageRules</c> (#80 slice 3). A resource no rule matches goes under the default stage and is counted.
/// </summary>
public static class AzureShapeParser
{
    public const string SourceName = "azure";

    public static PipelineShapeFragment Parse(string json, PlatformDefinition system)
    {
        ArgumentNullException.ThrowIfNull(system);
        using var doc = JsonDocument.Parse(json);
        var rows = doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array ? [.. data.EnumerateArray()] : new List<JsonElement>();
        var located = rows.Where(r => Text(r, "name").Length > 0).Select(r => Locate(r, system)).ToList();
        var resources = located
            .GroupBy(r => r.Stage, StringComparer.OrdinalIgnoreCase)
            .Select(g => new EnvironmentResources(g.Key, [.. g.Select(r => r.Resource)]))
            .ToList();
        return new PipelineShapeFragment(SourceName, !Truncated(doc.RootElement), [], [], [], Notes(doc.RootElement, located, system)) { Resources = resources };
    }

    private static (string Stage, string Resource) Locate(JsonElement row, PlatformDefinition system)
    {
        var name = Text(row, "name");
        var stage = system.InferStageFromAzureResourceName(name, Text(row, "resourceGroup")) ?? system.DefaultAzureStage;
        return (stage, $"{Text(row, "type")}/{name}".ToLowerInvariant());
    }

    private static List<string> Notes(JsonElement root, List<(string Stage, string Resource)> located, PlatformDefinition system)
    {
        var notes = new List<string>();
        var unmapped = located.Count(r => string.Equals(r.Stage, system.DefaultAzureStage, StringComparison.OrdinalIgnoreCase));
        if (unmapped > 0)
        {
            notes.Add($"{unmapped} Azure resource(s) matched no stage rule and are listed under {system.DefaultAzureStage}");
        }
        if (Truncated(root))
        {
            notes.Add("Resource Graph returned more resources than one page; the rest were not read");
        }
        return notes;
    }

    private static bool Truncated(JsonElement root) => root.TryGetProperty("$skipToken", out var token) && token.ValueKind == JsonValueKind.String;

    private static string Text(JsonElement row, string name)
        => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;
}

/// <summary>
/// Reads the Azure resources in the system's declared resource groups with one Resource Graph query per discovery (#80 slice 3).
/// Read-only, through the twin's existing service principal; a system in another subscription waits for its own connector.
/// </summary>
public sealed class AzurePipelineShapeSource(IHttpClientFactory httpClientFactory, IOptions<AzureOptions> options, TokenCredential? credential = null) : IPipelineShapeSource
{
    public string Name => AzureShapeParser.SourceName;

    public async Task<PipelineShapeFragment> DiscoverAsync(PlatformDefinition system, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(system);
        var opts = options.Value;
        if (credential is null && string.IsNullOrWhiteSpace(opts.ClientSecret))
        {
            // Not an outage: without credentials infrastructure is simply not part of the shape.
            return new PipelineShapeFragment(Name, true, [], [], [], ["Azure credentials not configured; infrastructure not read"]);
        }
        if (!string.Equals(system.Azure.SubscriptionId, opts.SubscriptionId, StringComparison.OrdinalIgnoreCase))
        {
            return PipelineShapeFragment.Unavailable(Name, $"Azure subscription {system.Azure.SubscriptionId} has no configured connector yet");
        }
        var json = await QueryAsync(system, opts, ct);
        return json is null ? PipelineShapeFragment.Unavailable(Name, "Resource Graph query failed") : AzureShapeParser.Parse(json, system);
    }

    public static string Query(PlatformDefinition system)
    {
        ArgumentNullException.ThrowIfNull(system);
        var groups = string.Join(",", system.Azure.ResourceGroups.Select(g => $"'{g.Replace("'", "", StringComparison.Ordinal)}'"));
        return $"resources | where resourceGroup in~ ({groups}) | project name, type, resourceGroup | order by name asc";
    }

    private async Task<string?> QueryAsync(PlatformDefinition system, AzureOptions opts, CancellationToken ct)
    {
        var token = await (credential ?? new ClientSecretCredential(opts.TenantId, opts.ClientId, opts.ClientSecret))
            .GetTokenAsync(new TokenRequestContext(["https://management.azure.com/.default"]), ct);
        using var arm = httpClientFactory.CreateClient("azure-arm");
        arm.BaseAddress = new Uri("https://management.azure.com/");
        arm.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        var body = JsonSerializer.Serialize(new { subscriptions = new[] { opts.SubscriptionId }, query = Query(system), options = new Dictionary<string, int> { ["$top"] = 1000 } });
        using var response = await arm.PostAsync("providers/Microsoft.ResourceGraph/resources?api-version=2022-10-01",
            new StringContent(body, Encoding.UTF8, "application/json"), ct);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : null;
    }
}
