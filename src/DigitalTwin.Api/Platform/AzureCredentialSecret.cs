using System.Text.Json;
using DigitalTwin.Azure;

namespace DigitalTwin.Api.Platform;

/// <summary>
/// An extra Azure instance's credential (#78 slice 4): one secret holding <c>{"tenantId","clientId","clientSecret"}</c>, read
/// from <c>Twin:ConnectorSecrets:{credentialSecret}</c>. A missing or unreadable value gives options without a credential, so
/// the instance fails with that reason; the value itself is never logged or echoed.
/// </summary>
public static class AzureCredentialSecret
{
    public static AzureOptions ToOptions(string? secretJson, string subscriptionId)
    {
        var options = new AzureOptions { SubscriptionId = subscriptionId };
        if (string.IsNullOrWhiteSpace(secretJson))
        {
            return options;
        }
        try
        {
            using var doc = JsonDocument.Parse(secretJson);
            options.TenantId = Read(doc.RootElement, "tenantId");
            options.ClientId = Read(doc.RootElement, "clientId");
            options.ClientSecret = Read(doc.RootElement, "clientSecret");
        }
        catch (JsonException)
        {
            // Unreadable: left without a credential.
        }
        return options;
    }

    private static string Read(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;
}
