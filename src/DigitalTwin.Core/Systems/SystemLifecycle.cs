namespace DigitalTwin.Core.Systems;

/// <summary>
/// Which mirrored systems are retired (#77, ADR-059): removed from the twin's config, so the twin stops observing them while their
/// history stays readable. The primary system is never retired, and ids the registry does not know are ignored.
/// </summary>
public sealed class SystemLifecycle(SystemRegistry registry)
{
    private volatile HashSet<string> _retired = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<string> Retired => _retired;

    public bool IsRetired(string? systemId) => systemId is not null && _retired.Contains(systemId);

    /// <summary>Replaces the retired set; returns the ids now retired, in order.</summary>
    public IReadOnlyList<string> Apply(IEnumerable<string> retired)
    {
        var set = retired
            .Where(id => registry.Find(id) is { } system && !string.Equals(system.SystemSlug, registry.Primary.SystemSlug, StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _retired = set;
        return [.. set.Order(StringComparer.OrdinalIgnoreCase)];
    }
}
