using System.Text.Json;
using DigitalTwin.Core.Projections;
using DigitalTwin.Core.Work;
using DigitalTwin.GitHub;
using Xunit;

namespace DigitalTwin.Tests;

public sealed class WorkItemColumnHistoryTests
{
    private static string History(double openHours) => $$"""
        [
          { "column": "TDD", "enteredAt": "2026-11-15T01:57:45Z", "leftAt": "2026-11-15T02:51:47Z", "hours": 0.9 },
          { "column": "Done", "enteredAt": "2026-11-15T02:51:47Z", "leftAt": null, "hours": {{openHours}} }
        ]
        """;

    private static string Normalize(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return WorkItemColumnHistory.Normalize(doc.RootElement);
    }

    [Fact]
    public void TheOpenColumnsGrowingHoursDoNotChangeTheWorkItemsContentHash()
    {
        WorkItemSnapshot Item(double openHours) => new() { Id = "cmdemo1-workorders#1763", ColumnHistoryJson = Normalize(History(openHours)) };

        Assert.Equal(StateObservations.ContentHash(StateKinds.WorkItem, Item(276.0)), StateObservations.ContentHash(StateKinds.WorkItem, Item(276.4)));
    }

    [Fact]
    public void ClosedEntriesKeepTheirHoursAndTheOpenEntryKeepsWhenItStarted()
    {
        var entries = JsonElement.Parse(Normalize(History(276.0))).EnumerateArray().ToList();

        Assert.Equal(0.9, entries[0].GetProperty("hours").GetDouble());
        Assert.False(entries[1].TryGetProperty("hours", out _));
        Assert.Equal("2026-11-15T02:51:47Z", entries[1].GetProperty("enteredAt").GetString());
    }

    [Fact]
    public void LeavingAColumnIsStillAChange()
    {
        var open = Normalize(History(1.0));
        var left = Normalize(History(1.0).Replace("\"leftAt\": null", "\"leftAt\": \"2026-11-16T02:51:47Z\""));

        Assert.NotEqual(open, left);
    }

    [Fact]
    public void HistoryIsStoredCompact()
    {
        Assert.DoesNotContain("\n", Normalize(History(2.0)));
    }
}
