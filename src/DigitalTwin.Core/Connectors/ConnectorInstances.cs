using System.Text.RegularExpressions;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Core.Connectors;

/// <summary>
/// One configured connector instance (#78). Secrets are referenced by name only; the value is read from configuration
/// (<c>Twin:ConnectorSecrets:{name}</c>, typically a Container App secret backed by Key Vault) and never stored here.
/// </summary>
public sealed record ConnectorInstanceDefinition(
    string Id,
    ConnectorKind Kind,
    string SystemId,
    string? CredentialSecret = null,
    string? WebhookSecret = null)
{
    /// <summary>True for the instances the twin always runs for its primary system (today's sources).</summary>
    public bool IsDefault { get; init; }
}

/// <summary>
/// Every connector instance the twin runs: the four default instances of the primary system (unchanged behaviour) plus any
/// configured extras. Validation fails startup on a duplicate or malformed id, an unknown system, or an unsupported extra.
/// </summary>
public sealed partial class ConnectorInstanceCatalog
{
    /// <summary>Kinds that can run as an extra instance today. Others fail closed until their sources take per-instance settings.</summary>
    public static readonly IReadOnlySet<ConnectorKind> ExtraKinds = new HashSet<ConnectorKind> { ConnectorKind.Octopus, ConnectorKind.Azure };

    /// <summary>Kinds that receive webhooks, so an extra instance of them names its webhook secret. Azure extras only poll.</summary>
    private static readonly IReadOnlySet<ConnectorKind> WebhookKinds = new HashSet<ConnectorKind> { ConnectorKind.GitHub, ConnectorKind.Octopus };

    private readonly Dictionary<string, ConnectorInstanceDefinition> _byId;

    public ConnectorInstanceCatalog(SystemRegistry registry, IEnumerable<ConnectorInstanceDefinition> extras)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(extras);
        var primary = registry.Primary.SystemSlug;
        var defaults = new[]
        {
            new ConnectorInstanceDefinition($"github:{primary}", ConnectorKind.GitHub, primary) { IsDefault = true },
            new ConnectorInstanceDefinition($"octopus:{primary}", ConnectorKind.Octopus, primary) { IsDefault = true },
            new ConnectorInstanceDefinition($"azure:{primary}", ConnectorKind.Azure, primary) { IsDefault = true },
            new ConnectorInstanceDefinition($"probes:{primary}", ConnectorKind.Probe, primary) { IsDefault = true }
        };

        var errors = new List<string>();
        var extraList = extras.ToList();
        foreach (var extra in extraList)
        {
            if (!IdPattern().IsMatch(extra.Id))
            {
                errors.Add($"'{extra.Id}': ids are lower-case letters, digits, ':' and '-', for example octopus:contoso.");
            }
            if (registry.Find(extra.SystemId) is null)
            {
                errors.Add($"'{extra.Id}': system '{extra.SystemId}' is not a mirrored system.");
            }
            if (!ExtraKinds.Contains(extra.Kind))
            {
                errors.Add($"'{extra.Id}': {extra.Kind} connectors cannot run as extra instances yet; supported: {string.Join(", ", ExtraKinds)}.");
            }
            if (string.IsNullOrWhiteSpace(extra.CredentialSecret))
            {
                errors.Add($"'{extra.Id}': an extra instance needs credentialSecret (the name of its API key secret).");
            }
            if (WebhookKinds.Contains(extra.Kind) && string.IsNullOrWhiteSpace(extra.WebhookSecret))
            {
                errors.Add($"'{extra.Id}': an extra instance needs webhookSecret (the name of its webhook secret).");
            }
        }

        var all = defaults.Concat(extraList.Select(e => e with { IsDefault = false })).ToList();
        errors.AddRange(all.GroupBy(i => i.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => $"'{g.Key}': connector instance ids must be unique."));
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("Invalid Twin:Connectors:Instances: " + string.Join(" ", errors));
        }

        Instances = all;
        Extras = all.Where(i => !i.IsDefault).ToList();
        _byId = all.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<ConnectorInstanceDefinition> Instances { get; }

    public IReadOnlyList<ConnectorInstanceDefinition> Extras { get; }

    public ConnectorInstanceDefinition? Find(string? id) => id is not null && _byId.TryGetValue(id, out var found) ? found : null;

    [GeneratedRegex("^[a-z0-9][a-z0-9:-]{2,62}$")]
    private static partial Regex IdPattern();
}
