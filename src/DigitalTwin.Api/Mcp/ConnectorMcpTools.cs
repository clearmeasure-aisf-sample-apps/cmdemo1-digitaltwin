using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using DigitalTwin.Application.Connectors;
using ModelContextProtocol.Server;

namespace DigitalTwin.Api.Mcp;

/// <summary>Connector health (#78): which connector instances feed the twin and whether each is delivering.</summary>
[McpServerToolType]
public sealed class ConnectorMcpTools(ConnectorHost connectors)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [McpServerTool(Name = "get_connector_health", Title = "Get Connector Health", ReadOnly = true, Idempotent = true)]
    [Description("List every connector instance feeding the digital twin (GitHub, Octopus, Azure, health probes), with the system and scope it covers, status (Pending, Healthy, Unhealthy), last attempt and success, lag in seconds, consecutive failures and the last error. One unhealthy connector never stops the others.")]
    public string GetConnectorHealth() => JsonSerializer.Serialize(connectors.GetHealth(), JsonOptions);
}
