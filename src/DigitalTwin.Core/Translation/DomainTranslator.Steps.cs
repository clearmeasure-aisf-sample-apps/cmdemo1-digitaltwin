using System.Globalization;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Pipelines;

namespace DigitalTwin.Core.Translation;

public static partial class DomainTranslator
{
    /// <summary>Octopus's built-in package acquisition: a step in task details, never one in the deployment process.</summary>
    public const string AcquirePackagesStep = "Acquire packages";

    private sealed partial class Session
    {
        // ---------------- Shape lookups ----------------

        private PipelineShape? ShapeOf(string systemId) => shapes.GetValueOrDefault(systemId);

        /// <summary>The discovered release project of a pipeline: its explicit Octopus project map first, then the pipeline's own slug.</summary>
        private ProjectShape? ProjectOf(PlatformDefinition system, string? pipelineId)
        {
            if (ShapeOf(system.SystemSlug) is not { } shape || string.IsNullOrWhiteSpace(pipelineId))
            {
                return null;
            }
            var slugs = system.OctopusProjectPipelines.Where(kv => kv.Value.Equals(pipelineId, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key)
                .Concat(system.Pipelines.Where(p => p.Id.Equals(pipelineId, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(p.OctopusProjectSlug)).Select(p => p.OctopusProjectSlug!))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return shape.Projects.Where(p => slugs.Contains(p.Slug)).OrderBy(p => p.Slug, StringComparer.Ordinal).FirstOrDefault();
        }

        private DeploymentStepShape? ShapeStep(PlatformDefinition system, string? pipelineId, string name)
            => ProjectOf(system, pipelineId)?.Steps.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        private BuildShape? BuildShapeOf(DomainEvent build)
        {
            if (ShapeOf(build.SystemId) is not { } shape || build.BuildId is null || string.IsNullOrWhiteSpace(build.StepName))
            {
                return null;
            }
            var repository = build.BuildId[..build.BuildId.IndexOf(":run:", StringComparison.Ordinal)];
            repository = AfterLast(repository, '/');
            return shape.Builds.FirstOrDefault(b => AfterLast(b.Repository, '/').Equals(repository, StringComparison.OrdinalIgnoreCase)
                && b.Workflow.Equals(build.StepName, StringComparison.Ordinal));
        }

        // ---------------- Rollups ----------------

        /// <summary>
        /// Build terminal events carry their steps' metrics reports (#83), latest per kind and suite, with a summary in the title.
        /// Deployment terminal events carry how their steps finished.
        /// </summary>
        private void AddStepRollups()
        {
            var all = _order.Select(id => _events[id]).ToList();
            var reports = all.Where(e => e is { Type: DomainEventTypes.BuildStepCompleted, Metrics: not null, BuildId: not null })
                .ToLookup(e => (e.SystemId, e.BuildId));
            var deploySteps = all.Where(e => e is { Type: DomainEventTypes.DeploymentStepCompleted, DeploymentId: not null })
                .ToLookup(e => (e.SystemId, e.DeploymentId));
            foreach (var ev in all)
            {
                if (ev.Type is DomainEventTypes.BuildSucceeded or DomainEventTypes.BuildFailed)
                {
                    var metrics = reports[(ev.SystemId, ev.BuildId)]
                        .GroupBy(r => (r.Metrics!.Kind, r.Metrics.Suite, r.Metrics.Findings?.Category))
                        .Select(g => g.OrderByDescending(r => r.OccurredAt).ThenBy(r => r.Id, StringComparer.Ordinal).First().Metrics!)
                        .OrderBy(m => Array.IndexOf([.. BuildMetricKinds.All], m.Kind))
                        .ThenBy(m => m.Suite, StringComparer.Ordinal)
                        .ThenBy(m => m.Findings?.Category, StringComparer.Ordinal)
                        .ToList();
                    if (metrics.Count > 0)
                    {
                        _events[ev.Id] = _events[ev.Id] with
                        {
                            StepMetrics = metrics,
                            Title = $"{_events[ev.Id].Title}; {string.Join("; ", metrics.Select(m => m.Describe()))}"
                        };
                    }
                }
                else if (IsDeploymentTerminal(ev) && ev.StepKind is null)
                {
                    var steps = deploySteps[(ev.SystemId, ev.DeploymentId)].ToList();
                    if (steps.Count > 0)
                    {
                        _events[ev.Id] = _events[ev.Id] with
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
                }
            }
        }

        // ---------------- Expected vs actual ----------------

        /// <summary>
        /// Terminal builds and deployments get the discovered shape's expected steps against the steps that ran (#80). Only when the
        /// system has a shape, the build or project is in it, and at least one of its step facts was observed: a run seen only by the
        /// poll is not shown with every step missing.
        /// </summary>
        private void AddStepCoverage()
        {
            if (shapes.Count == 0)
            {
                return;
            }
            var all = _order.Select(id => _events[id]).ToList();
            var jobs = all.Where(e => e is { RuleId: TranslationRules.BuildStepStarted or TranslationRules.BuildStepCompleted, BuildId: not null })
                .ToLookup(e => (e.SystemId, e.BuildId));
            var deploySteps = all.Where(e => e is { Type: DomainEventTypes.DeploymentStepCompleted or DomainEventTypes.DeploymentStepStarted, DeploymentId: not null })
                .ToLookup(e => (e.SystemId, e.DeploymentId));
            foreach (var ev in all)
            {
                var coverage = ev.Type switch
                {
                    DomainEventTypes.BuildSucceeded or DomainEventTypes.BuildFailed or DomainEventTypes.BuildCanceled => BuildCoverage(ev, jobs[(ev.SystemId, ev.BuildId)]),
                    _ when IsDeploymentTerminal(ev) && ev.StepKind is null => DeploymentCoverage(ev, deploySteps[(ev.SystemId, ev.DeploymentId)]),
                    _ => null
                };
                if (coverage is null)
                {
                    continue;
                }
                var current = _events[ev.Id];
                _events[ev.Id] = current with { StepCoverage = coverage, Title = current.Title + CoverageSuffix(coverage) };
            }
        }

        private StepCoverage? BuildCoverage(DomainEvent build, IEnumerable<DomainEvent> jobEvents)
        {
            var named = jobEvents.Where(j => !string.IsNullOrWhiteSpace(j.StepName)).ToList();
            if (named.Count == 0 || BuildShapeOf(build) is not { } shape)
            {
                return null;
            }
            // A job seen only as started still ran; one seen only as skipped did not.
            var ran = named.GroupBy(j => StepNames.Collapse(j.StepName!), StringComparer.Ordinal)
                .Where(g => g.Any(j => j.Outcome != StepOutcomes.Skipped))
                .Select(g => g.Key)
                .ToList();
            var expected = shape.Jobs.ToList();
            return new StepCoverage(
                ShapeOf(build.SystemId)!.Fingerprint,
                expected,
                Ordered(ran, expected),
                [.. expected.Where(e => !ran.Contains(e, StringComparer.Ordinal))],
                Ordered(ran.Where(r => !expected.Contains(r, StringComparer.Ordinal)), expected),
                []);
        }

        private StepCoverage? DeploymentCoverage(DomainEvent deployment, IEnumerable<DomainEvent> stepEvents)
        {
            var steps = stepEvents.ToList();
            var system = registry.Find(deployment.SystemId);
            if (steps.Count == 0 || system is null || deployment.Stage is null || ProjectOf(system, deployment.PipelineId) is not { } project)
            {
                return null;
            }
            var inStage = project.Steps.Where(s => project.EnvironmentsOf(s).Contains(deployment.Stage, StringComparer.OrdinalIgnoreCase)).ToList();
            var expected = inStage.Where(s => s is { Disabled: false, Kind: not DeploymentStepKinds.Rollback }).ToList();
            var signedOff = steps.Any(s => s is { StepKind: StepKinds.SignOffGate, Outcome: StepOutcomes.Answered or StepOutcomes.Passed });
            // A skipped step is in task details but did not run (its condition was not met, or an earlier step failed).
            var ranNames = steps.Where(s => !string.IsNullOrWhiteSpace(s.StepName) && s.Outcome != StepOutcomes.Skipped
                    && s is not { StepKind: StepKinds.SignOffGate, RuleId: TranslationRules.SignOffAnswered })
                .Select(s => s.StepName!)
                .Where(n => !n.Equals(AcquirePackagesStep, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            bool Ran(DeploymentStepShape s) => ranNames.Contains(s.Name, StringComparer.OrdinalIgnoreCase)
                || (s.Kind == DeploymentStepKinds.SignOffGate && signedOff);

            var notRun = expected.Where(s => !Ran(s)).ToList();
            var notReached = new List<string>();
            if (deployment.Type is DomainEventTypes.DeploymentFailed or DomainEventTypes.DeploymentCanceled)
            {
                // Steps after the last one that ran (in process order) were never reached.
                var order = project.Steps.ToList();
                var lastRan = order.FindLastIndex(Ran);
                notReached = [.. notRun.Where(s => order.IndexOf(s) > lastRan).Select(s => s.Name)];
            }
            var all = project.Steps.Select(s => s.Name).ToList();
            var expectedNames = expected.Select(s => s.Name).ToList();
            var ran = ranNames.Concat(signedOff ? expected.Where(s => s.Kind == DeploymentStepKinds.SignOffGate).Select(s => s.Name) : [])
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return new StepCoverage(
                ShapeOf(system.SystemSlug)!.Fingerprint,
                expectedNames,
                Ordered(ran, all),
                [.. notRun.Select(s => s.Name).Where(n => !notReached.Contains(n, StringComparer.Ordinal))],
                Ordered(ranNames.Where(n => !all.Contains(n, StringComparer.OrdinalIgnoreCase)), all),
                notReached);
        }

        /// <summary>Names in the shape's order, then the rest by name.</summary>
        private static List<string> Ordered(IEnumerable<string> names, IReadOnlyList<string> order)
            => [.. names.OrderBy(n => IndexIn(order, n)).ThenBy(n => n, StringComparer.Ordinal)];

        private static int IndexIn(IReadOnlyList<string> order, string name)
        {
            for (var i = 0; i < order.Count; i++)
            {
                if (order[i].Equals(name, StringComparison.OrdinalIgnoreCase))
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
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"expected {(coverage.Missing.Count == 1 ? "step" : "steps")} not run: {string.Join(", ", coverage.Missing)}"));
            }
            if (coverage.Unexpected.Count > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{(coverage.Unexpected.Count == 1 ? "step" : "steps")} not in the pipeline shape: {string.Join(", ", coverage.Unexpected)}"));
            }
            return parts.Count == 0 ? "" : "; " + string.Join("; ", parts);
        }
    }
}
