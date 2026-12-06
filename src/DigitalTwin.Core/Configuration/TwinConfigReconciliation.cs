using System.Text.Json;

namespace DigitalTwin.Core.Configuration;

/// <summary>A commit of the twin's GitOps config: its SHA, who made it and when (#77).</summary>
public sealed record TwinConfigRevision(string Sha, string? Author, DateTimeOffset? At);

/// <summary>The twin config read at one revision: the system files, the platform files they name, and the revision that added each file.</summary>
public sealed record TwinConfigSnapshot(
    TwinConfigRevision Revision,
    IReadOnlyList<TwinSystemConfig> Files,
    IReadOnlyDictionary<string, string> Platforms,
    IReadOnlyDictionary<string, TwinConfigRevision> AddedIn);

/// <summary>Reads the twin's GitOps config at its latest revision; null when the config cannot be read right now.</summary>
public interface ITwinConfigSource
{
    Task<TwinConfigSnapshot?> ReadAsync(CancellationToken ct);
}

/// <summary>One system in the last good config, with the revision that added it.</summary>
public sealed record TwinConfigSystem(string SystemId, string File, TwinConfigRevision? AddedIn);

/// <summary>What applying the config changes on a running twin: systems to start observing, to retire, and to keep.</summary>
public sealed record TwinConfigPlan(IReadOnlyList<string> Added, IReadOnlyList<string> Retired, IReadOnlyList<string> Kept)
{
    public bool InSync => Added.Count == 0 && Retired.Count == 0;
}

/// <summary>Pure steps of the twin config reconciler (#77): which systems a snapshot names and how they differ from a running twin.</summary>
public static class TwinConfigReconciliation
{
    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The systems in a validated snapshot, ordered by id.</summary>
    public static IReadOnlyList<TwinConfigSystem> Systems(TwinConfigSnapshot snapshot)
        => [.. snapshot.Files
            .Select(f => new TwinConfigSystem(SystemId(f.Json), f.File, snapshot.AddedIn.GetValueOrDefault(f.File)))
            .OrderBy(s => s.SystemId, StringComparer.Ordinal)];

    /// <summary>Running systems missing from the config are retired; configured systems the twin does not run yet are added.</summary>
    public static TwinConfigPlan Plan(IEnumerable<string> running, IEnumerable<string> desired)
    {
        var have = running.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var want = desired.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new TwinConfigPlan(
            [.. want.Where(s => !have.Contains(s)).Order(StringComparer.Ordinal)],
            [.. have.Where(s => !want.Contains(s)).Order(StringComparer.Ordinal)],
            [.. have.Where(want.Contains).Order(StringComparer.Ordinal)]);
    }

    private static string SystemId(string json)
    {
        using var doc = JsonDocument.Parse(json, Options);
        return doc.RootElement.GetProperty("system").GetString() ?? string.Empty;
    }
}
