using System.Globalization;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Pipelines;

namespace DigitalTwin.Core.Translation;

public static partial class DomainTranslator
{
    /// <summary>Octopus's built-in package acquisition: a step in task details, never one in the deployment process.</summary>
    private const string AcquirePackagesStep = "Acquire packages";

    /// <summary>Names listed in a title before "and N more"; the structured fields hold every name.</summary>
    private const int TitleNames = 3;

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    private static readonly Dictionary<string, int> MetricKindOrder = BuildMetricKinds.All
        .Select((kind, i) => (kind, i)).ToDictionary(x => x.kind, x => x.i, StringComparer.Ordinal);

    private sealed partial class Session
    {
        private readonly Dictionary<(string System, string Pipeline), ProjectShape?> _projects = [];

        // ---------------- Shape lookups ----------------

        private PipelineShape? ShapeOf(string systemId) => shapes.GetValueOrDefault(systemId);

        /// <summary>
        /// The discovered release project of a pipeline: the one project in the shape that the pipeline's Octopus project map or slug
        /// names. A pipeline with several projects in the shape gets none, so a deployment is never compared with another project's process.
        /// </summary>
        private ProjectShape? ProjectOf(PlatformDefinition system, string? pipelineId)
        {
            if (ShapeOf(system.SystemSlug) is not { } shape || string.IsNullOrWhiteSpace(pipelineId))
            {
                return null;
            }
            var key = (system.SystemSlug.ToLowerInvariant(), pipelineId.ToLowerInvariant());
            if (_projects.TryGetValue(key, out var cached))
            {
                return cached;
            }
            var slugs = system.OctopusProjectPipelines.Where(kv => kv.Value.Equals(pipelineId, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key)
                .Concat(system.Pipelines.Where(p => p.Id.Equals(pipelineId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(p.OctopusProjectSlug)).Select(p => p.OctopusProjectSlug!))
                .ToHashSet(Names);
            var candidates = shape.Projects.Where(p => slugs.Contains(p.Slug)).ToList();
            var project = candidates.Count == 1 ? candidates[0] : null;
            _projects[key] = project;
            return project;
        }

        private DeploymentStepShape? ShapeStep(PlatformDefinition system, string? pipelineId, string name)
            => ProjectOf(system, pipelineId)?.Steps.FirstOrDefault(s => Names.Equals(s.Name, name));

        private BuildShape? BuildShapeOf(DomainEvent build)
        {
            if (ShapeOf(build.SystemId) is not { } shape || build.BuildId is null || string.IsNullOrWhiteSpace(build.StepName)
                || RunOf(build.BuildId) is not { } run)
            {
                return null;
            }
            var repository = run.Repository;
            return shape.Builds.FirstOrDefault(b => SameRepository(b.Repository, repository) && Names.Equals(b.Workflow, build.StepName));
        }

        /// <summary>Owner and name must both match when both carry an owner; otherwise the name alone.</summary>
        private static bool SameRepository(string a, string b)
            => a.Contains('/', StringComparison.Ordinal) && b.Contains('/', StringComparison.Ordinal)
                ? Names.Equals(a, b)
                : Names.Equals(AfterLast(a, '/'), AfterLast(b, '/'));

        /// <summary>A build id is <c>{repository}:run:{run}:{attempt}</c>.</summary>
        private static (string Repository, string Run, int Attempt)? RunOf(string buildId)
        {
            var at = buildId.IndexOf(":run:", StringComparison.Ordinal);
            if (at < 0)
            {
                return null;
            }
            var rest = buildId[(at + 5)..].Split(':');
            var attempt = rest.Length > 1 && int.TryParse(rest[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) ? a : 1;
            return (buildId[..at], $"{buildId[..at]}:run:{rest[0]}", attempt);
        }

        // ---------------- Rollups ----------------

        /// <summary>
        /// Terminal builds carry their steps' metrics reports (#83), latest per kind, suite and findings category, with a summary in the
        /// title. Terminal deployments carry how their steps finished.
        /// </summary>
        private void AddStepRollups()
        {
            var all = _order.Select(id => _events[id]).ToList();
            var reports = all.Where(e => e is { Type: DomainEventTypes.BuildStepCompleted, Metrics: not null, BuildId: not null })
                .ToLookup(e => (e.SystemId, e.BuildId));
            var deploySteps = all.Where(e => e is { RuleId: TranslationRules.DeploymentStep or TranslationRules.SignOffAnswered, DeploymentId: not null })
                .ToLookup(e => (e.SystemId, e.DeploymentId));
            foreach (var ev in all)
            {
                if (ev.Type is DomainEventTypes.BuildSucceeded or DomainEventTypes.BuildFailed or DomainEventTypes.BuildCanceled)
                {
                    RollUpMetrics(ev, reports[(ev.SystemId, ev.BuildId)]);
                }
                else if (IsDeploymentTerminal(ev) && ev.StepKind is null)
                {
                    RollUpSteps(ev, deploySteps[(ev.SystemId, ev.DeploymentId)].ToList());
                }
            }
        }

        private void RollUpMetrics(DomainEvent build, IEnumerable<DomainEvent> reports)
        {
            var metrics = reports
                .GroupBy(r => (r.Metrics!.Kind, r.Metrics.Suite, r.Metrics.Findings?.Category))
                .Select(g => g.OrderByDescending(r => r.OccurredAt).ThenBy(r => r.Id, StringComparer.Ordinal).First().Metrics!)
                .OrderBy(m => MetricKindOrder.GetValueOrDefault(m.Kind, int.MaxValue))
                .ThenBy(m => m.Suite, StringComparer.Ordinal)
                .ThenBy(m => m.Findings?.Category, StringComparer.Ordinal)
                .ToList();
            if (metrics.Count == 0)
            {
                return;
            }
            var current = _events[build.Id];
            _events[build.Id] = current with { StepMetrics = metrics, Title = $"{current.Title}; {Listed(metrics.Select(m => m.Describe()).ToList(), "; ")}" };
        }

        private void RollUpSteps(DomainEvent deployment, List<DomainEvent> steps)
        {
            if (!steps.Exists(s => s.RuleId == TranslationRules.DeploymentStep))
            {
                return;
            }
            _events[deployment.Id] = _events[deployment.Id] with
            {
                StepTotals = new DeploymentStepTotals(
                    steps.Count(s => s.Outcome is StepOutcomes.Passed or StepOutcomes.Answered),
                    steps.Count(s => s.Outcome == StepOutcomes.Failed),
                    steps.Count(s => s.Outcome == StepOutcomes.Skipped),
                    steps.Count(s => s.Outcome == StepOutcomes.Canceled),
                    steps.Count(s => s.DeploymentMetrics?.Warning == true),
                    Math.Round(steps.Sum(s => s.DurationSeconds ?? 0), 1))
            };
        }

        // ---------------- Expected vs actual ----------------

        /// <summary>
        /// Terminal builds and deployments get the discovered shape's expected steps against the steps that ran (#80). Only when the
        /// system has a shape, the build or project is in it, and at least one of the run's own step facts was observed (a job event,
        /// or a task-details step): a run seen only by the poll or only through sign-off webhooks is not shown with every step missing.
        /// </summary>
        private void AddStepCoverage()
        {
            if (shapes.Count == 0)
            {
                return;
            }
            var all = _order.Select(id => _events[id]).ToList();
            var jobs = all.Where(e => e is { RuleId: TranslationRules.BuildStepStarted or TranslationRules.BuildStepCompleted, BuildId: not null })
                .ToLookup(e => (e.SystemId, RunOf(e.BuildId!)?.Run));
            var deploySteps = all.Where(e => e is { RuleId: TranslationRules.DeploymentStep or TranslationRules.SignOffAnswered or TranslationRules.SignOffWaiting, DeploymentId: not null })
                .ToLookup(e => (e.SystemId, e.DeploymentId));
            foreach (var ev in all)
            {
                if (CoverageOf(ev, jobs, deploySteps) is { } coverage)
                {
                    var current = _events[ev.Id];
                    _events[ev.Id] = current with { StepCoverage = coverage, Title = current.Title + CoverageSuffix(coverage) };
                }
            }
        }

        private StepCoverage? CoverageOf(DomainEvent ev, ILookup<(string, string?), DomainEvent> jobs, ILookup<(string, string?), DomainEvent> deploySteps)
        {
            if (ev.Type is DomainEventTypes.BuildSucceeded or DomainEventTypes.BuildFailed or DomainEventTypes.BuildCanceled)
            {
                return ev.BuildId is not null && RunOf(ev.BuildId) is { } run ? BuildCoverage(ev, run.Attempt, jobs[(ev.SystemId, run.Run)]) : null;
            }
            return IsDeploymentTerminal(ev) && ev.StepKind is null ? DeploymentCoverage(ev, deploySteps[(ev.SystemId, ev.DeploymentId)].ToList()) : null;
        }

        /// <summary>
        /// A re-run of failed jobs (attempt 2+) runs only those jobs, so jobs that passed, or were skipped by their condition, in an
        /// earlier attempt of the same run carry over.
        /// </summary>
        private StepCoverage? BuildCoverage(DomainEvent build, int attempt, IEnumerable<DomainEvent> runJobs)
        {
            var jobs = runJobs.Select(j => (Job: j, RunOf(j.BuildId!)?.Attempt ?? 1))
                .Where(x => !string.IsNullOrWhiteSpace(x.Job.StepName)
                    && (x.Item2 == attempt || (x.Item2 < attempt && x.Job.Outcome is StepOutcomes.Passed or StepOutcomes.Skipped)))
                .Select(x => (x.Job, Attempt: x.Item2))
                .ToList();
            if (jobs.TrueForAll(x => x.Attempt != attempt) || BuildShapeOf(build) is not { } shape)
            {
                return null;
            }
            var byName = jobs.GroupBy(x => StepNames.Collapse(x.Job.StepName!), Names).ToList();
            // A job seen only as started still ran; one seen only as skipped did not.
            var ran = byName.Where(g => g.Any(x => x.Job.Outcome != StepOutcomes.Skipped)).Select(g => g.Key).ToList();
            var skipped = byName.Where(g => g.All(x => x.Job.Outcome == StepOutcomes.Skipped)).Select(g => g.Key).ToList();
            var expected = shape.Jobs.ToList();
            return new StepCoverage(
                ShapeOf(build.SystemId)!.Fingerprint,
                expected,
                Ordered(ran, expected),
                [.. expected.Where(e => !ran.Contains(e, Names) && !skipped.Contains(e, Names))],
                Ordered(ran.Where(r => !expected.Contains(r, Names)), expected),
                [],
                [.. expected.Where(e => skipped.Contains(e, Names))]);
        }

        private StepCoverage? DeploymentCoverage(DomainEvent deployment, List<DomainEvent> events)
        {
            // Only task-details steps are the run's own steps; sign-off webhooks alone do not switch coverage on.
            var steps = events.Where(s => s.RuleId == TranslationRules.DeploymentStep && !string.IsNullOrWhiteSpace(s.StepName)
                && !Names.Equals(s.StepName, AcquirePackagesStep)).ToList();
            var system = registry.Find(deployment.SystemId);
            if (steps.Count == 0 || system is null || deployment.Stage is null || ProjectOf(system, deployment.PipelineId) is not { } project)
            {
                return null;
            }
            var order = project.Steps.ToList();
            var inStage = order.Where(s => project.EnvironmentsOf(s).Contains(deployment.Stage, Names)).ToList();
            var expected = inStage.Where(s => s is { Disabled: false, Kind: not DeploymentStepKinds.Rollback }).ToList();
            var signedOff = events.Any(s => s.RuleId == TranslationRules.SignOffAnswered);
            var ranNames = steps.Where(s => s.Outcome != StepOutcomes.Skipped).Select(s => s.StepName!).Distinct(Names).ToList();
            var skippedNames = steps.Where(s => s.Outcome == StepOutcomes.Skipped).Select(s => s.StepName!).Distinct(Names).ToList();
            bool Ran(DeploymentStepShape s) => ranNames.Contains(s.Name, Names) || (s.Kind == DeploymentStepKinds.SignOffGate && signedOff);

            var notRun = expected.Where(s => !Ran(s)).ToList();
            var notReached = NotReached(deployment, steps, order, notRun);
            var skipped = notRun.Where(s => !notReached.Contains(s.Name, Names) && skippedNames.Contains(s.Name, Names)).Select(s => s.Name).ToList();
            var orderNames = order.Select(s => s.Name).ToList();
            var ran = ranNames.Concat(signedOff ? expected.Where(s => s.Kind == DeploymentStepKinds.SignOffGate).Select(s => s.Name) : [])
                .Distinct(Names).ToList();
            var stageNames = inStage.Select(s => s.Name).ToList();
            return new StepCoverage(
                ShapeOf(system.SystemSlug)!.Fingerprint,
                [.. expected.Select(s => s.Name)],
                Ordered(ran, orderNames),
                [.. notRun.Select(s => s.Name).Where(n => !notReached.Contains(n, Names) && !skipped.Contains(n, Names))],
                Ordered(ranNames.Where(n => !stageNames.Contains(n, Names)), orderNames),
                notReached,
                skipped);
        }

        /// <summary>
        /// On a failed or canceled deployment, expected steps after the first failed or canceled step that did not run were never
        /// reached. Anchoring on the failure, not on the last step that ran, keeps an "always run" step at the end from hiding them.
        /// </summary>
        private static List<string> NotReached(DomainEvent deployment, List<DomainEvent> steps, List<DeploymentStepShape> order, List<DeploymentStepShape> notRun)
        {
            if (deployment.Type is not (DomainEventTypes.DeploymentFailed or DomainEventTypes.DeploymentCanceled))
            {
                return [];
            }
            var stoppedAt = steps.Where(s => s.Outcome is StepOutcomes.Failed or StepOutcomes.Canceled)
                .Select(s => order.FindIndex(o => Names.Equals(o.Name, s.StepName)))
                .Where(i => i >= 0)
                .DefaultIfEmpty(-1)
                .Min();
            return [.. notRun.Where(s => order.IndexOf(s) > stoppedAt).Select(s => s.Name)];
        }

        /// <summary>Names in the shape's order, then the rest by name.</summary>
        private static List<string> Ordered(IEnumerable<string> names, IReadOnlyList<string> order)
            => [.. names.OrderBy(n => IndexIn(order, n)).ThenBy(n => n, StringComparer.Ordinal)];

        private static int IndexIn(IReadOnlyList<string> order, string name)
        {
            for (var i = 0; i < order.Count; i++)
            {
                if (Names.Equals(order[i], name))
                {
                    return i;
                }
            }
            return int.MaxValue;
        }

        private static string CoverageSuffix(StepCoverage coverage)
        {
            var parts = new List<string>();
            if (coverage.Missing.Count > 0)
            {
                parts.Add($"expected {(coverage.Missing.Count == 1 ? "step" : "steps")} not run: {Listed(coverage.Missing, ", ")}");
            }
            if (coverage.Unexpected.Count > 0)
            {
                parts.Add($"{(coverage.Unexpected.Count == 1 ? "step" : "steps")} not in the pipeline shape: {Listed(coverage.Unexpected, ", ")}");
            }
            return parts.Count == 0 ? "" : "; " + string.Join("; ", parts);
        }

        /// <summary>The first <see cref="TitleNames"/> items, then "and N more".</summary>
        private static string Listed(IReadOnlyList<string> items, string separator)
            => items.Count <= TitleNames
                ? string.Join(separator, items)
                : string.Create(CultureInfo.InvariantCulture, $"{string.Join(separator, items.Take(TitleNames))} and {items.Count - TitleNames} more");
    }
}
