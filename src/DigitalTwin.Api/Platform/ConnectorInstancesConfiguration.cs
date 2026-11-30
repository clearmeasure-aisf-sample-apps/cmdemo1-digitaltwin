using System.Text.Json;
using System.Text.Json.Serialization;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Api.Platform;

/// <summary>
/// Extra connector instances from <c>Twin:Connectors:Instances</c>, a JSON array such as
/// <c>[{"id":"octopus:contoso","kind":"Octopus","system":"contoso","credentialSecret":"octopus-api-key-contoso","webhookSecret":"webhook-secret-contoso"}]</c>.
/// Without it the twin runs only its four default instances.
/// </summary>
public static class ConnectorInstancesConfiguration
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static ConnectorInstanceCatalog Load(IConfiguration configuration, SystemRegistry registry)
    {
        var json = configuration["Twin:Connectors:Instances"];
        return new ConnectorInstanceCatalog(registry, string.IsNullOrWhiteSpace(json) ? [] : Parse(json));
    }

    public static IReadOnlyList<ConnectorInstanceDefinition> Parse(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<List<Entry>>(json, Json) ?? [])
                .Select(e => new ConnectorInstanceDefinition(e.Id ?? "", e.Kind, e.System ?? "", e.CredentialSecret, e.WebhookSecret))
                .ToList();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Twin:Connectors:Instances is not a valid JSON array of connector instances: {ex.Message}", ex);
        }
    }

    /// <summary>The value of a named connector secret, or null when it is not configured.</summary>
    public static string? Secret(IConfiguration configuration, string? name)
        => string.IsNullOrWhiteSpace(name) ? null : configuration[$"Twin:ConnectorSecrets:{name}"] is { Length: > 0 } value ? value : null;

    private sealed record Entry(string? Id, ConnectorKind Kind, string? System, string? CredentialSecret, string? WebhookSecret);
}
