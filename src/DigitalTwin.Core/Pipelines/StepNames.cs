using System.Text.RegularExpressions;

namespace DigitalTwin.Core.Pipelines;

/// <summary>Step names as the shape and the translator both compare them.</summary>
public static partial class StepNames
{
    /// <summary>A matrix shard's job name as its job: "Acceptance Tests [shard 2/6]" → "Acceptance Tests".</summary>
    public static string Collapse(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Shard().Replace(name, "").Trim();
    }

    [GeneratedRegex(@"\s*\[shard\s+\d+/\d+\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Shard();
}
