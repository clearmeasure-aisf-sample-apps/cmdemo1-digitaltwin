using System.Text.Json;
using System.Text.RegularExpressions;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Ports;

namespace DigitalTwin.GitHub;

/// <summary>Pure parsing of GitHub Actions workflows and the jobs of their latest default-branch run into build shapes.</summary>
public static partial class GitHubShapeParser
{
    public const string SourceName = "github";

    /// <summary>Workflow definitions (<c>actions/workflows</c>) that are real files, active, not dynamic (Copilot, Dependabot).</summary>
    public static IReadOnlyList<(long Id, string Name, string Path)> ActiveWorkflows(string workflowsJson)
    {
        using var doc = JsonDocument.Parse(workflowsJson);
        if (!doc.RootElement.TryGetProperty("workflows", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return [.. arr.EnumerateArray()
            .Where(w => Str(w, "state") == "active" && (Str(w, "path") ?? "").StartsWith(".github/workflows/", StringComparison.Ordinal))
            .Select(w => (w.TryGetProperty("id", out var id) && id.TryGetInt64(out var n) ? n : 0, Str(w, "name") ?? "", Str(w, "path") ?? ""))
            .Where(w => w.Item1 > 0)];
    }

    /// <summary>The latest completed run id in a <c>workflows/{id}/runs</c> response, or null.</summary>
    public static long? LatestRunId(string runsJson)
    {
        using var doc = JsonDocument.Parse(runsJson);
        return doc.RootElement.TryGetProperty("workflow_runs", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Select(r => r.TryGetProperty("id", out var id) && id.TryGetInt64(out var n) ? n : (long?)null).FirstOrDefault(n => n is not null)
            : null;
    }

    /// <summary>Job names of a run, matrix shards collapsed ("Acceptance Tests [shard 2/6]" → "Acceptance Tests").</summary>
    public static IReadOnlyList<string> Jobs(string jobsJson)
    {
        using var doc = JsonDocument.Parse(jobsJson);
        if (!doc.RootElement.TryGetProperty("jobs", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return [.. arr.EnumerateArray()
            .Select(j => Str(j, "name"))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => Shard().Replace(n!, "").Trim())
            .Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Marks each repository's integration build: the workflow running integration builds, else the one running tests.</summary>
    public static IReadOnlyList<BuildShape> MarkIntegrationBuilds(IEnumerable<BuildShape> builds)
    {
        var list = builds.ToList();
        var chosen = list.GroupBy(b => b.Repository, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(b => Rank(b)).ThenBy(b => b.Workflow, StringComparer.Ordinal).FirstOrDefault(b => Rank(b) < 2))
            .Where(b => b is not null)
            .Select(b => b!)
            .ToHashSet();
        return [.. list.Select(b => b with { IsIntegrationBuild = chosen.Contains(b) })];
    }

    private static int Rank(BuildShape b)
        => b.Jobs.Any(j => j.Contains("integration", StringComparison.OrdinalIgnoreCase)) ? 0
            : b.Jobs.Any(j => j.Contains("test", StringComparison.OrdinalIgnoreCase)) ? 1
            : 2;

    [GeneratedRegex(@"\s*\[shard\s+\d+/\d+\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Shard();

    internal static string? Str(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// Reads a system's builds from GitHub Actions (read-only): each active workflow and the jobs of its latest completed run on the
/// repository's default branch. ETag-cached through <see cref="GitHubApiClient"/>; honours the REST pause.
/// </summary>
public sealed class GitHubPipelineShapeSource(GitHubApiClient gh) : IPipelineShapeSource
{
    public string Name => GitHubShapeParser.SourceName;

    public async Task<PipelineShapeFragment> DiscoverAsync(PlatformDefinition system, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(system);
        var org = system.GitHub.Org;
        var repos = system.GitHub.ObservedRepositories
            .Where(r => !system.GitHub.RetiredRepositories.Contains(r, StringComparer.OrdinalIgnoreCase)
                && !r.Equals(system.GitHub.TwinRepository, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var builds = new List<BuildShape>();
        var notes = new List<string>();
        var complete = true;
        try
        {
            foreach (var repo in repos)
            {
                var meta = await gh.GetApiAsync($"repos/{org}/{repo}", bypassPause: false, ct);
                var workflows = await gh.GetApiAsync($"repos/{org}/{repo}/actions/workflows?per_page=100", bypassPause: false, ct);
                if (!meta.Success || !workflows.Success || meta.Body is null || workflows.Body is null)
                {
                    complete = false;
                    notes.Add($"{repo}: {(meta.RateLimited || workflows.RateLimited ? "GitHub REST paused" : $"HTTP {(int)workflows.StatusCode}")}");
                    continue;
                }
                using var metaDoc = JsonDocument.Parse(meta.Body);
                var branch = GitHubShapeParser.Str(metaDoc.RootElement, "default_branch") ?? "main";
                foreach (var (id, name, path) in GitHubShapeParser.ActiveWorkflows(workflows.Body))
                {
                    var runs = await gh.GetApiAsync($"repos/{org}/{repo}/actions/workflows/{id}/runs?branch={Uri.EscapeDataString(branch)}&status=completed&per_page=1", bypassPause: false, ct);
                    if (!runs.Success || runs.Body is null)
                    {
                        complete = false;
                        continue;
                    }
                    if (GitHubShapeParser.LatestRunId(runs.Body) is not { } runId)
                    {
                        continue; // Never ran on the default branch (pull-request-only workflow): not part of the delivery build.
                    }
                    var jobs = await gh.GetApiAsync($"repos/{org}/{repo}/actions/runs/{runId}/jobs?per_page=100", bypassPause: false, ct);
                    if (!jobs.Success || jobs.Body is null)
                    {
                        complete = false;
                        continue;
                    }
                    builds.Add(new BuildShape(repo, name, path, GitHubShapeParser.Jobs(jobs.Body), false));
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return PipelineShapeFragment.Unavailable(Name, $"GitHub unavailable: {ex.Message}");
        }
        if (!complete && notes.Count == 0)
        {
            notes.Add("Some workflow runs could not be read");
        }
        return new PipelineShapeFragment(Name, complete, GitHubShapeParser.MarkIntegrationBuilds(builds), [], [], notes);
    }
}
