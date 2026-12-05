using DigitalTwin.Core.Pipelines;
using System.Text.Json;
using System.Text.RegularExpressions;
using DigitalTwin.Core.Observation;

namespace DigitalTwin.Core.Systems;

/// <summary>
/// Maps every fact to its system (and repository and pipeline) from what the fact itself says: the GitHub repository or project board,
/// the Octopus instance and space, or the Azure subscription and resource group. Routing is derived on read and never mutates a fact,
/// so history recorded before the registry existed routes the same way. Every fact gets a route; none is dropped.
/// </summary>
public sealed partial class SystemRouter(SystemRegistry registry)
{
    private const int MaxPayloadScan = 64 * 1024;

    public SystemRegistry Registry => registry;

    public FactRoute Route(ObservedEvent fact)
    {
        ArgumentNullException.ThrowIfNull(fact);
        return fact.Source switch
        {
            EventSourceKind.GitHub => RouteGitHub(fact) ?? ByPipeline(fact),
            EventSourceKind.Octopus => RouteOctopus(fact) ?? ByPipeline(fact),
            EventSourceKind.Azure => RouteAzure(fact) ?? ByPipeline(fact),
            EventSourceKind.Twin => RouteTwinSystemFact(fact) ?? ByPipeline(fact),
            _ => ByPipeline(fact)
        };
    }

    private FactRoute? RouteGitHub(ObservedEvent fact)
    {
        if (TryParseGitHubUrl(fact.SourceUrl, out var org, out var repo, out var project))
        {
            if (project is { } number)
            {
                var board = registry.FindByProjectBoard(org, number);
                var locator = $"github.com/orgs/{org}/projects/{number}";
                return board is null
                    ? FactRoute.Unrecognized(null, locator)
                    : FactRoute.ForSystem(board.SystemSlug, null, fact.PipelineId, locator);
            }
            return GitHubRepository(fact, org, repo!);
        }

        return RepositoryFromPayload(fact.PayloadJson) is { } fullName && fullName.Split('/') is [var payloadOrg, var payloadRepo]
            ? GitHubRepository(fact, payloadOrg, payloadRepo)
            : null;
    }

    private FactRoute GitHubRepository(ObservedEvent fact, string org, string repo)
    {
        var locator = SystemRegistry.RepositoryKey(org, repo);
        if (registry.IsTwinRepository(org, repo))
        {
            return FactRoute.ForPlatform(locator, fact.PipelineId, locator);
        }
        var system = registry.FindByRepository(org, repo);
        return system is null
            ? FactRoute.Unrecognized(locator, $"github.com/{locator}")
            : FactRoute.ForSystem(system.SystemSlug, locator, system.ResolvePipelineIdFromRepository(repo), $"github.com/{locator}");
    }

    private FactRoute? RouteOctopus(ObservedEvent fact)
    {
        var match = fact.SourceUrl is null ? null : OctopusUrl().Match(fact.SourceUrl);
        if (match is null || !match.Success)
        {
            return null;
        }
        var server = match.Groups["server"].Value;
        var space = match.Groups["space"].Value;
        var locator = SystemRegistry.OctopusKey(server, space);
        if (registry.IsTwinPipeline(fact.PipelineId))
        {
            return FactRoute.ForPlatform(null, fact.PipelineId, locator);
        }
        var system = registry.FindByOctopusSpace(server, space);
        return system is null
            ? FactRoute.Unrecognized(null, locator)
            : FactRoute.ForSystem(system.SystemSlug, null, fact.PipelineId, locator);
    }

    /// <summary>The twin's own per-system facts (a pipeline shape change, #80) name their system in the subject.</summary>
    private FactRoute? RouteTwinSystemFact(ObservedEvent fact)
        => fact.SubjectType == PipelineShapeChangedFact.SubjectType && registry.Find(fact.SubjectId) is { } system
            ? FactRoute.ForSystem(system.SystemSlug, null, null, $"system:{system.SystemSlug}")
            : null;

    private FactRoute? RouteAzure(ObservedEvent fact)
    {
        var text = fact.PayloadJson.Length > MaxPayloadScan ? fact.PayloadJson[..MaxPayloadScan] : fact.PayloadJson;
        var match = AzureScope().Match(text);
        if (!match.Success)
        {
            return null;
        }
        var subscription = match.Groups["sub"].Value;
        var resourceGroup = match.Groups["rg"].Value;
        var locator = SystemRegistry.AzureKey(subscription, resourceGroup);
        if (registry.IsTwinPipeline(fact.PipelineId))
        {
            return FactRoute.ForPlatform(null, fact.PipelineId, locator);
        }
        var system = registry.FindByAzureScope(subscription, resourceGroup);
        return system is null
            ? FactRoute.Unrecognized(null, locator)
            : FactRoute.ForSystem(system.SystemSlug, null, fact.PipelineId, locator);
    }

    /// <summary>Facts that name no repository, space or Azure scope (probes, the twin's own findings) route by a single-owner pipeline id;
    /// a pipeline id no system declares is unrecognized, one several systems declare is platform-level (ambiguous, never guessed).</summary>
    private FactRoute ByPipeline(ObservedEvent fact)
    {
        if (registry.IsTwinPipeline(fact.PipelineId))
        {
            return FactRoute.ForPlatform(null, fact.PipelineId, $"pipeline:{fact.PipelineId}");
        }
        if (string.IsNullOrWhiteSpace(fact.PipelineId))
        {
            // Nothing names a system: the twin's own observations (e.g. reconciliation) are platform-level.
            return FactRoute.ForPlatform(null, null, null);
        }
        var system = registry.FindBySinglePipelineOwner(fact.PipelineId);
        if (system is not null)
        {
            return FactRoute.ForSystem(system.SystemSlug, null, fact.PipelineId, $"pipeline:{fact.PipelineId}");
        }
        // A pipeline no system declares is not the twin's own; a pipeline several systems declare cannot be guessed.
        return registry.IsDeclaredPipeline(fact.PipelineId)
            ? FactRoute.ForPlatform(null, fact.PipelineId, $"pipeline:{fact.PipelineId}")
            : FactRoute.Unrecognized(null, $"pipeline:{fact.PipelineId}");
    }

    internal static bool TryParseGitHubUrl(string? url, out string org, out string? repo, out int? project)
    {
        org = string.Empty;
        repo = null;
        project = null;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts is ["orgs", var projectOrg, "projects", var number, ..] && int.TryParse(number, out var n))
        {
            org = projectOrg;
            project = n;
            return true;
        }
        if (parts.Length >= 2 && !parts[0].Equals("orgs", StringComparison.OrdinalIgnoreCase))
        {
            org = parts[0];
            repo = parts[1];
            return true;
        }
        return false;
    }

    private static string? RepositoryFromPayload(string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson) || payloadJson.Length > 4 * MaxPayloadScan || !payloadJson.Contains("full_name", StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("repository", out var repository)
                && repository.ValueKind == JsonValueKind.Object
                && repository.TryGetProperty("full_name", out var fullName)
                && fullName.ValueKind == JsonValueKind.String
                    ? fullName.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^(?<server>https?://[^#]+?)/app#/(?<space>Spaces-\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OctopusUrl();

    [GeneratedRegex(@"/subscriptions/(?<sub>[0-9a-fA-F-]{36})/resourceGroups/(?<rg>[^/""\s]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AzureScope();
}
