namespace DigitalTwin.Core.Pipelines;

/// <summary>Step names as the shape and the translator both compare them.</summary>
public static class StepNames
{
    private const string ShardMarker = "[shard";

    /// <summary>A matrix shard's job name as its job: "Acceptance Tests [shard 2/6]" → "Acceptance Tests".</summary>
    public static string Collapse(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var at = name.LastIndexOf(ShardMarker, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return name.Trim();
        }
        var end = name.IndexOf(']', at);
        if (end < 0 || !IsShardNumber(name.AsSpan(at + ShardMarker.Length, end - at - ShardMarker.Length)))
        {
            return name.Trim();
        }
        return (name[..at] + name[(end + 1)..]).Trim();
    }

    /// <summary>" 2/6": whitespace, digits, a slash, digits.</summary>
    private static bool IsShardNumber(ReadOnlySpan<char> text)
    {
        var trimmed = text.TrimStart();
        if (trimmed.Length == text.Length)
        {
            return false;
        }
        var slash = trimmed.IndexOf('/');
        return slash > 0 && slash < trimmed.Length - 1 && AllDigits(trimmed[..slash]) && AllDigits(trimmed[(slash + 1)..]);
    }

    private static bool AllDigits(ReadOnlySpan<char> text)
    {
        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }
        return true;
    }
}
