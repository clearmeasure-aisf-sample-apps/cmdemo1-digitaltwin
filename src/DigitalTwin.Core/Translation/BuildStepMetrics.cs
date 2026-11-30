using System.Globalization;

namespace DigitalTwin.Core.Translation;

/// <summary>
/// A build step's numbers, published by CI under the build-step metrics convention (docs/build-step-metrics.md, #83).
/// Neutral: no vendor terms; any CI connector that reads the convention fills it. Only the section of the step's kind is set.
/// </summary>
public sealed record BuildStepMetrics
{
    /// <summary>Convention kind: <see cref="BuildMetricKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>Tests only: unit, integration or acceptance.</summary>
    public string? Suite { get; init; }

    public TestCounts? Tests { get; init; }
    public CoverageMeasure? Coverage { get; init; }
    public WarningCounts? Warnings { get; init; }
    public ArchitectureRuleCounts? Architecture { get; init; }
    public FindingCounts? Findings { get; init; }

    /// <summary>The <see cref="StepKinds"/> value for this report.</summary>
    public string StepKind => Kind switch
    {
        BuildMetricKinds.Tests => Suite switch
        {
            "unit" => StepKinds.UnitTests,
            "integration" => StepKinds.IntegrationTests,
            "acceptance" => StepKinds.AcceptanceTests,
            _ => StepKinds.Other
        },
        BuildMetricKinds.Coverage => StepKinds.CoverageRatchet,
        BuildMetricKinds.Warnings => StepKinds.Compile,
        BuildMetricKinds.Architecture => StepKinds.ArchitectureRules,
        BuildMetricKinds.Findings => Findings?.Category == "security" ? StepKinds.SecurityScan : StepKinds.StaticAnalysis,
        _ => StepKinds.Other
    };

    /// <summary>One line in plain words, e.g. "1,198 passed, 2 failed, 0 skipped".</summary>
    public string Describe() => Kind switch
    {
        BuildMetricKinds.Tests when Tests is { } t => I($"{t.Passed:N0} passed, {t.Failed:N0} failed, {t.Skipped:N0} skipped"),
        BuildMetricKinds.Coverage when Coverage is { } c => c.BaselinePercent is { } b
            ? I($"{c.LinePercent:0.0}% line coverage against a {b:0.0}% baseline")
            : I($"{c.LinePercent:0.0}% line coverage (no baseline)"),
        BuildMetricKinds.Warnings when Warnings is { } w => I($"{w.Count:N0} {Plural(w.Count, "warning")}{(w.WarningsAsErrors ? " (warnings are errors)" : "")}"),
        BuildMetricKinds.Architecture when Architecture is { } a => a.Rules is { } r
            ? I($"{a.Violations:N0} architecture rule {Plural(a.Violations, "violation")} across {r:N0} rule {Plural(r, "check")}")
            : I($"{a.Violations:N0} architecture rule {Plural(a.Violations, "violation")}"),
        BuildMetricKinds.Findings when Findings is { } f =>
            I($"{(f.Tool is null ? "" : f.Tool + ": ")}{f.Critical:N0} critical, {f.High:N0} high, {f.Medium:N0} medium, {f.Low:N0} low"),
        _ => Kind
    };

    private static string Plural(long n, string word) => n == 1 ? word : word + "s";

    private static string I(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}

public static class BuildMetricKinds
{
    public const string Tests = "tests";
    public const string Coverage = "coverage";
    public const string Warnings = "warnings";
    public const string Architecture = "architecture";
    public const string Findings = "findings";

    public static IReadOnlyList<string> All { get; } = [Tests, Coverage, Warnings, Architecture, Findings];
}

public sealed record TestCounts(long Passed, long Failed, long Skipped);

public sealed record CoverageMeasure(double LinePercent, double? BaselinePercent);

public sealed record WarningCounts(long Count, bool WarningsAsErrors);

public sealed record ArchitectureRuleCounts(long Violations, long? Rules);

/// <summary>Findings by severity. <see cref="Category"/> is "security" (security scan) or "static-analysis".</summary>
public sealed record FindingCounts(string Category, string? Tool, long Critical, long High, long Medium, long Low);
