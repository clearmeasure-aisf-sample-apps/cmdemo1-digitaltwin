using System.Text.Json;
using DigitalTwin.Core.Translation;

namespace DigitalTwin.Core.Normalization;

/// <summary>
/// Reads the build-step metrics convention (docs/build-step-metrics.md, #83) from a check run's output summary: the marker
/// <c>&lt;!-- twin-build-metrics/v1 --&gt;</c> followed by one fenced <c>json</c> block. Any repository that publishes a
/// check this way reports its numbers with no twin code change. Never throws; anything malformed is not a report.
/// </summary>
public static class BuildMetricsConvention
{
    public const string Marker = "<!-- twin-build-metrics/v1 -->";
    public const string Schema = "twin-build-metrics/v1";

    /// <summary>The check-name prefix the convention recommends ("metrics / unit-tests"); the marker, not the name, decides.</summary>
    public const string CheckNamePrefix = "metrics / ";

    public const int MaxBlockChars = 16 * 1024;
    public const int MaxStepChars = 100;
    private const int MaxToolChars = 60;
    private static readonly string[] Severities = ["critical", "high", "medium", "low"];

    /// <summary>A parsed report: the step name, the workflow run it belongs to, and its metrics.</summary>
    public sealed record Report(string Step, long? RunId, int? RunAttempt, BuildStepMetrics Metrics);

    public static bool HasMarker(string? summary) => summary is not null && summary.Contains(Marker, StringComparison.Ordinal);

    public static Report? TryParse(string? summary)
    {
        if (!HasMarker(summary))
        {
            return null;
        }
        var at = summary!.IndexOf(Marker, StringComparison.Ordinal) + Marker.Length;
        var open = summary.IndexOf("```json", at, StringComparison.Ordinal);
        if (open < 0)
        {
            return null;
        }
        var start = open + "```json".Length;
        var close = summary.IndexOf("```", start, StringComparison.Ordinal);
        if (close < 0 || close - start > MaxBlockChars)
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(summary.AsMemory(start, close - start));
            return Read(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Report? Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || Str(root, "schema") != Schema)
        {
            return null;
        }
        var step = Str(root, "step")?.Trim();
        var kind = Str(root, "kind");
        if (!IsStepName(step) || kind is null || !BuildMetricKinds.All.Contains(kind))
        {
            return null;
        }
        var metrics = kind switch
        {
            BuildMetricKinds.Tests => Tests(root),
            BuildMetricKinds.Coverage => Coverage(root),
            BuildMetricKinds.Warnings => Warnings(root),
            BuildMetricKinds.Architecture => Architecture(root),
            _ => Findings(root)
        };
        if (metrics is null)
        {
            return null;
        }
        var runId = Count(root, "runId");
        var attempt = Count(root, "runAttempt");
        return new Report(step, runId is > 0 ? runId : null, attempt is > 0 and <= int.MaxValue ? (int)attempt : null, metrics);
    }

    private static BuildStepMetrics? Tests(JsonElement root)
    {
        var suite = Str(root, "suite");
        if (suite is not ("unit" or "integration" or "acceptance") || !Section(root, "tests", out var t)
            || Count(t, "passed") is not { } passed || Count(t, "failed") is not { } failed)
        {
            return null;
        }
        return new BuildStepMetrics { Kind = BuildMetricKinds.Tests, Suite = suite, Tests = new TestCounts(passed, failed, Count(t, "skipped") ?? 0) };
    }

    private static BuildStepMetrics? Coverage(JsonElement root)
    {
        if (!Section(root, "coverage", out var c) || Percent(c, "linePercent") is not { } line)
        {
            return null;
        }
        var hasBaseline = c.TryGetProperty("baselinePercent", out var b) && b.ValueKind != JsonValueKind.Null;
        var baseline = Percent(c, "baselinePercent");
        if (hasBaseline && baseline is null)
        {
            return null;
        }
        return new BuildStepMetrics { Kind = BuildMetricKinds.Coverage, Coverage = new CoverageMeasure(line, baseline) };
    }

    private static BuildStepMetrics? Warnings(JsonElement root)
    {
        if (!Section(root, "warnings", out var w) || Count(w, "count") is not { } count)
        {
            return null;
        }
        var asErrors = w.TryGetProperty("warningsAsErrors", out var e) && e.ValueKind == JsonValueKind.True;
        return new BuildStepMetrics { Kind = BuildMetricKinds.Warnings, Warnings = new WarningCounts(count, asErrors) };
    }

    private static BuildStepMetrics? Architecture(JsonElement root)
    {
        if (!Section(root, "architecture", out var a) || Count(a, "violations") is not { } violations)
        {
            return null;
        }
        return new BuildStepMetrics { Kind = BuildMetricKinds.Architecture, Architecture = new ArchitectureRuleCounts(violations, Count(a, "rules")) };
    }

    private static BuildStepMetrics? Findings(JsonElement root)
    {
        if (!Section(root, "findings", out var f))
        {
            return null;
        }
        var category = Str(f, "category");
        if (category is not ("security" or "static-analysis"))
        {
            return null;
        }
        var tool = Str(f, "tool")?.Trim();
        if (tool is { Length: 0 } || tool?.Length > MaxToolChars || tool?.Any(char.IsControl) == true)
        {
            tool = null;
        }
        long[] severities = [.. Severities.Select(s => Count(f, s) ?? -1)];
        if (severities.Any(n => n < 0))
        {
            return null;
        }
        return new BuildStepMetrics
        {
            Kind = BuildMetricKinds.Findings,
            Findings = new FindingCounts(category, tool, severities[0], severities[1], severities[2], severities[3])
        };
    }

    /// <summary>Letters, digits, space and <c>. _ ( ) / -</c>, starting with a letter or digit: the step is part of a fact's subject key.</summary>
    public static bool IsStepName([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? step)
        => !string.IsNullOrEmpty(step) && step.Length <= MaxStepChars && char.IsAsciiLetterOrDigit(step[0])
            && step.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '_' or '(' or ')' or '/' or '-');

    private static bool Section(JsonElement root, string name, out JsonElement section)
        => root.TryGetProperty(name, out section) && section.ValueKind == JsonValueKind.Object;

    private static string? Str(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A whole, non-negative number, or null.</summary>
    private static long? Count(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : null;

    /// <summary>A finite percentage in [0, 100], or null.</summary>
    private static double? Percent(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) && d is >= 0 and <= 100
            ? Math.Round(d, 2)
            : null;
}
