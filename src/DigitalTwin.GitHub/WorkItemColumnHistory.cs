using System.Text.Json;
using System.Text.Json.Nodes;

namespace DigitalTwin.GitHub;

/// <summary>
/// The column history from the status feed, made stable for change detection. The feed recomputes "hours" for the column
/// an item is still in (leftAt null) on every refresh, so every item it lists, including ones Done for weeks, looked
/// changed every 20 minutes and was journaled again as a whole work-item observation. The open entry's hours are dropped
/// (they are now minus enteredAt), and the JSON is stored compact instead of indented.
/// </summary>
public static class WorkItemColumnHistory
{
    public static string Normalize(JsonElement history)
    {
        if (history.ValueKind != JsonValueKind.Array)
        {
            return history.GetRawText();
        }
        var array = JsonNode.Parse(history.GetRawText())!.AsArray();
        foreach (var entry in array.OfType<JsonObject>())
        {
            if (!entry.TryGetPropertyValue("leftAt", out var leftAt) || leftAt is null)
            {
                entry.Remove("hours");
            }
        }
        return array.ToJsonString();
    }
}
