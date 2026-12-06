using System.Text.Json;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Core.Configuration;

/// <summary>
/// A commit of the twin's GitOps config: its SHA, who made it and when (#77), and, when it came from a pull request, that pull
/// request and who merged it (ADR-062).
/// </summary>
public sealed record TwinConfigRevision(string Sha, string? Author, DateTimeOffset? At, int? PullRequest = null, string? MergedBy = null);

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

/// <summary>One system in the last good config, with the revision that added it and its health window override (ADR-062), if any.</summary>
public sealed record TwinConfigSystem(string SystemId, string File, TwinConfigRevision? AddedIn, bool Active = true, int? HealthWindowMinutes = null);

/// <summary>
/// The overrides of the last good twin config (#77, ADR-062): only what cannot be discovered. The translator reads each system's
/// health window from here; a new config revision changes it at once, without a restart.
/// </summary>
public sealed class TwinOverrides
{
    private volatile IReadOnlyDictionary<string, TimeSpan> _healthWindows = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The health window of each system whose config sets <c>overrides.healthWindowMinutes</c>.</summary>
    public IReadOnlyDictionary<string, TimeSpan> HealthWindows => _healthWindows;

    public void Apply(IEnumerable<TwinConfigSystem> systems)
        => _healthWindows = systems
            .Where(s => s.HealthWindowMinutes is > 0)
            .ToDictionary(s => s.SystemId, s => TimeSpan.FromMinutes(s.HealthWindowMinutes.GetValueOrDefault()), StringComparer.OrdinalIgnoreCase);
}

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
            .Select(f => new TwinConfigSystem(SystemId(f.Json), f.File, snapshot.AddedIn.GetValueOrDefault(f.File), IsActive(f.Json), HealthWindowMinutes(f.Json)))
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

    /// <summary>Each configured system's platform file content, by system id (systems whose platform file was not read are left out).</summary>
    public static IReadOnlyDictionary<string, string> PlatformsBySystem(TwinConfigSnapshot snapshot)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in snapshot.Files)
        {
            using var doc = JsonDocument.Parse(file.Json, Options);
            if (doc.RootElement.TryGetProperty("platform", out var path) && path.GetString() is { } p && snapshot.Platforms.TryGetValue(p, out var platform))
            {
                result[SystemId(file.Json)] = platform;
            }
        }
        return result;
    }

    /// <summary>
    /// The running registry plus the configured systems it does not have yet (ADR-061), each built from its platform file. When a
    /// platform file is missing or does not build, or the combined registry is invalid, the running registry is returned unchanged
    /// with the reason.
    /// </summary>
    public static (SystemRegistry Registry, IReadOnlyList<string> Added, string? Problem) WithAddedSystems(
        SystemRegistry running, IEnumerable<string> configured, IReadOnlyDictionary<string, string> platformsBySystem)
    {
        var toAdd = configured.Where(id => running.Find(id) is null).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
        if (toAdd.Count == 0)
        {
            return (running, [], null);
        }
        try
        {
            var added = new List<PlatformDefinition>();
            foreach (var id in toAdd)
            {
                if (!platformsBySystem.TryGetValue(id, out var json))
                {
                    return (running, [], $"system '{id}' has no readable platform file");
                }
                var definition = PlatformDefinition.FromJson(json);
                if (!string.Equals(definition.SystemSlug, id, StringComparison.OrdinalIgnoreCase))
                {
                    return (running, [], $"system '{id}' names a platform file for '{definition.SystemSlug}'");
                }
                added.Add(definition);
            }
            return (new SystemRegistry(running.Systems.Concat(added)), toAdd, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or ArgumentException or KeyNotFoundException)
        {
            return (running, [], $"adding {string.Join(", ", toAdd)} failed: {ex.Message}");
        }
    }

    /// <summary>The ids of the systems the twin should observe: every configured system not marked <c>"active": false</c>.</summary>
    public static IEnumerable<string> ActiveIds(IEnumerable<TwinConfigSystem> systems) => systems.Where(s => s.Active).Select(s => s.SystemId);

    private static bool IsActive(string json)
    {
        using var doc = JsonDocument.Parse(json, Options);
        return !doc.RootElement.TryGetProperty("active", out var active) || active.ValueKind != JsonValueKind.False;
    }

    private static int? HealthWindowMinutes(string json)
    {
        using var doc = JsonDocument.Parse(json, Options);
        return doc.RootElement.TryGetProperty("overrides", out var overrides) && overrides.ValueKind == JsonValueKind.Object
            && overrides.TryGetProperty("healthWindowMinutes", out var minutes) && minutes.ValueKind == JsonValueKind.Number && minutes.TryGetInt32(out var value)
            ? value
            : null;
    }

    private static string SystemId(string json)
    {
        using var doc = JsonDocument.Parse(json, Options);
        return doc.RootElement.GetProperty("system").GetString() ?? string.Empty;
    }
}
