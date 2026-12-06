using System.Text;
using System.Text.Json;
using DigitalTwin.Core.Configuration;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.GitHub;

/// <summary>
/// Reads the twin's GitOps config (#77) from the twin repository's default branch: the latest commit that touched
/// <c>twin-config/</c>, the system files and the platform files they name at that commit, and the commit that first added each
/// system file. Returns null when GitHub cannot be read, so the reconciler keeps its last good config.
/// </summary>
public sealed class GitHubTwinConfigSource(GitHubApiClient api, SystemRegistry registry) : ITwinConfigSource
{
    private const string SystemsFolder = "twin-config/systems";
    private const string SystemSuffix = ".system.json";
    private static readonly JsonDocumentOptions Options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public async Task<TwinConfigSnapshot?> ReadAsync(CancellationToken ct)
    {
        var github = registry.Primary.GitHub;
        var repo = $"repos/{github.Org}/{github.TwinRepository}";
        var head = await GetJsonAsync($"{repo}/commits?path=twin-config&per_page=1", ct);
        if (head is not { ValueKind: JsonValueKind.Array } || head.Value.GetArrayLength() == 0)
        {
            return null;
        }
        var revision = await WithMergerAsync(repo, Revision(head.Value[0]), ct);

        var listing = await GetJsonAsync($"{repo}/contents/{SystemsFolder}?ref={revision.Sha}", ct);
        if (listing is not { ValueKind: JsonValueKind.Array })
        {
            return null;
        }

        var files = new List<TwinSystemConfig>();
        var platforms = new Dictionary<string, string>(StringComparer.Ordinal);
        var addedIn = new Dictionary<string, TwinConfigRevision>(StringComparer.Ordinal);
        foreach (var name in listing.Value.EnumerateArray().Select(e => e.GetProperty("name").GetString() ?? string.Empty)
                     .Where(n => n.EndsWith(SystemSuffix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var json = await GetFileAsync(repo, $"{SystemsFolder}/{name}", revision.Sha, ct);
            if (json is null)
            {
                return null;
            }
            files.Add(new TwinSystemConfig(name, json));
            if (PlatformPath(json) is { } platform && !platforms.ContainsKey(platform)
                && await GetFileAsync(repo, platform, revision.Sha, ct) is { } platformJson)
            {
                platforms[platform] = platformJson;
            }
            var history = await GetJsonAsync($"{repo}/commits?path={SystemsFolder}/{name}&per_page=100", ct);
            if (history is { ValueKind: JsonValueKind.Array } && history.Value.GetArrayLength() > 0)
            {
                addedIn[name] = await WithMergerAsync(repo, Revision(history.Value[history.Value.GetArrayLength() - 1]), ct);
            }
        }
        return new TwinConfigSnapshot(revision, files, platforms, addedIn);
    }

    private static TwinConfigRevision Revision(JsonElement commit)
    {
        var sha = commit.GetProperty("sha").GetString() ?? string.Empty;
        var author = commit.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("login", out var login)
            ? login.GetString()
            : commit.GetProperty("commit").GetProperty("author").GetProperty("name").GetString();
        DateTimeOffset? at = commit.GetProperty("commit").GetProperty("committer").TryGetProperty("date", out var date) && date.TryGetDateTimeOffset(out var when)
            ? when
            : null;
        return new TwinConfigRevision(sha, author, at);
    }

    /// <summary>
    /// The merged pull request that brought the commit in and who merged it (ADR-062). A commit pushed directly, or one GitHub
    /// cannot answer for right now, keeps its author only.
    /// </summary>
    private async Task<TwinConfigRevision> WithMergerAsync(string repo, TwinConfigRevision revision, CancellationToken ct)
    {
        var pulls = await GetJsonAsync($"{repo}/commits/{revision.Sha}/pulls", ct);
        if (pulls is not { ValueKind: JsonValueKind.Array })
        {
            return revision;
        }
        var merged = pulls.Value.EnumerateArray()
            .FirstOrDefault(p => p.TryGetProperty("merged_at", out var at) && at.ValueKind == JsonValueKind.String);
        if (merged.ValueKind != JsonValueKind.Object || !merged.TryGetProperty("number", out var number) || !number.TryGetInt32(out var pr))
        {
            return revision;
        }
        var pull = await GetJsonAsync($"{repo}/pulls/{pr}", ct);
        var mergedBy = pull is { ValueKind: JsonValueKind.Object } && pull.Value.TryGetProperty("merged_by", out var by)
            && by.ValueKind == JsonValueKind.Object && by.TryGetProperty("login", out var login)
            ? login.GetString()
            : null;
        return revision with { PullRequest = pr, MergedBy = mergedBy };
    }

    private static string? PlatformPath(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, Options);
            return doc.RootElement.TryGetProperty("platform", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<string?> GetFileAsync(string repo, string path, string sha, CancellationToken ct)
    {
        var file = await GetJsonAsync($"{repo}/contents/{path}?ref={sha}", ct);
        if (file is not { ValueKind: JsonValueKind.Object } || !file.Value.TryGetProperty("content", out var content))
        {
            return null;
        }
        return Encoding.UTF8.GetString(Convert.FromBase64String((content.GetString() ?? string.Empty).Replace("\n", string.Empty, StringComparison.Ordinal)));
    }

    private async Task<JsonElement?> GetJsonAsync(string path, CancellationToken ct)
    {
        var result = await api.GetApiAsync(path, bypassPause: false, ct);
        if (!result.Success || string.IsNullOrEmpty(result.Body))
        {
            return null;
        }
        using var doc = JsonDocument.Parse(result.Body);
        return doc.RootElement.Clone();
    }
}
