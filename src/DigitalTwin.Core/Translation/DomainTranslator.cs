using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Core.Translation;

/// <summary>
/// Step 2 of the anti-corruption layer: turns routed journal facts into domain events in each system's language.
/// Pure and deterministic: the same facts, in any order, give the same events and ids. Every fact gets exactly one
/// <see cref="FactDisposition"/>; nothing is silently dropped. Rules come from <see cref="TranslationRules"/> and each
/// system's <see cref="PlatformDefinition"/> (deployable names, stage names and order).
/// </summary>
public static partial class DomainTranslator
{
    /// <summary>How long after a deployment ends an infrastructure change in its stage still counts as part of it.</summary>
    public static readonly TimeSpan DefaultCorrelationWindow = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan OpenDeploymentHorizon = TimeSpan.FromHours(2);
    private static readonly TimeSpan EarlyChangeAllowance = TimeSpan.FromMinutes(2);

    /// <param name="asOf">
    /// The moment the answer is for (the query's clock). Rollouts and recoveries are only concluded once their health
    /// window has passed by then. Null uses the latest fact's time, so the same facts always give the same events.
    /// </param>
    /// <param name="provenance">Release version → commit per system and pipeline; a production rollout with provenance is a ChangeDelivered.</param>
    /// <param name="shapes">Each system's discovered pipeline shape (#80): expected steps and deployment step kinds. Without one, no step coverage.</param>
    /// <param name="healthWindows">Per-system health window overrides from the twin config (ADR-062); other systems use <see cref="HealthWindow"/>.</param>
    public static TranslationResult Translate(IEnumerable<TranslationInput> inputs, SystemRegistry registry, TimeSpan? correlationWindow = null, DateTimeOffset? asOf = null,
        IEnumerable<ReleaseProvenance>? provenance = null, IEnumerable<PipelineShape>? shapes = null, IReadOnlyDictionary<string, TimeSpan>? healthWindows = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(registry);
        var ordered = inputs
            .GroupBy(i => i.Fact.IdempotencyKey, StringComparer.Ordinal)
            .Select(g => g.OrderBy(i => i.Fact.OccurredAt).ThenBy(i => i.Fact.Id).First())
            .OrderBy(i => i.Fact.OccurredAt)
            .ThenBy(i => i.Fact.IdempotencyKey, StringComparer.Ordinal)
            .ToList();
        var now = asOf ?? (ordered.Count == 0 ? DateTimeOffset.MinValue : ordered[^1].Fact.OccurredAt);
        var shapeBySystem = (shapes ?? []).GroupBy(x => x.SystemId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.DiscoveredAt).ThenBy(x => x.Fingerprint, StringComparer.Ordinal).First(), StringComparer.OrdinalIgnoreCase);
        var session = new Session(registry, correlationWindow ?? DefaultCorrelationWindow, now, provenance?.ToList() ?? [], shapeBySystem,
            healthWindows ?? new Dictionary<string, TimeSpan>());
        return session.Run(ordered);
    }

    /// <summary>Stable id: translator version, rule and logical key. Redelivery and replay give the same id.</summary>
    public static string EventId(string ruleId, string systemId, string logicalKey)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{TranslationRules.Version}|{ruleId}|{systemId}|{logicalKey}"));
        return "de-" + Convert.ToHexStringLower(bytes.AsSpan(0, 16));
    }

    /// <summary>Stage label as people say it: short names upper-case (TDD, UAT), longer ones capitalized (Prod).</summary>
    public static string StageLabel(string stage)
        => string.IsNullOrEmpty(stage) ? stage
            : stage.Length <= 3 ? stage.ToUpperInvariant()
            : char.ToUpperInvariant(stage[0]) + stage[1..];

    [GeneratedRegex(@"\brelease\s+(?<v>[0-9][0-9A-Za-z.\-+_]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseVersion();

    private sealed partial class Session(SystemRegistry registry, TimeSpan window, DateTimeOffset asOf, List<ReleaseProvenance> provenance,
        Dictionary<string, PipelineShape> shapes, IReadOnlyDictionary<string, TimeSpan> healthWindows)
    {
        private readonly Dictionary<string, DomainEvent> _events = new(StringComparer.Ordinal);
        private readonly List<string> _order = [];
        private FactDisposition[] _dispositions = [];

        public TranslationResult Run(List<TranslationInput> facts)
        {
            _dispositions = new FactDisposition[facts.Count];
            var deferred = new List<(int Index, TranslationInput Input, PlatformDefinition System, TranslationRule Rule)>();
            for (var i = 0; i < facts.Count; i++)
            {
                var input = facts[i];
                var system = Classify(i, input, out var rule);
                if (system is null || rule is null)
                {
                    continue;
                }
                if (rule.Id is TranslationRules.RevisionChanged or TranslationRules.AzureChange or TranslationRules.HealthIncident)
                {
                    deferred.Add((i, input, system, rule));
                    continue;
                }
                Translate(i, input, system, rule);
            }

            // Infrastructure changes are explained by deployments, so they wait until every deployment is known.
            var deployments = DeploymentWindows();
            foreach (var (index, input, system, rule) in deferred.Where(d => d.Rule.Id != TranslationRules.HealthIncident))
            {
                ExplainInfrastructure(index, input, system, rule, deployments);
            }

            AddPromotions();
            var episodes = AddHealthEpisodes([.. deferred.Where(d => d.Rule.Id == TranslationRules.HealthIncident).Select(d => (d.Index, d.Input, d.System))]);
            AddRollouts(episodes);
            AddDeliveries();
            AddDecidingSteps();
            AddStepRollups();
            AddStepCoverage();

            var events = _order.Select(id => _events[id]).OrderBy(e => e.OccurredAt).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
            return new TranslationResult(events, _dispositions);
        }

        /// <summary>Returns the owning system and rule when the fact still needs translating; otherwise records its disposition.</summary>
        private PlatformDefinition? Classify(int index, TranslationInput input, out TranslationRule? rule)
        {
            rule = null;
            var fact = input.Fact;
            if (input.Route.Scope == FactScope.Platform || IsTwinAzureFact(input))
            {
                Dispose(index, fact, TranslationOutcome.Ignored, TranslationRules.PlatformOwnRuleId, "The twin's own repository, pipeline or resources (ADR-002)", null);
                return null;
            }
            var system = input.Route.Scope == FactScope.System ? registry.Find(input.Route.SystemId) : null;
            if (system is null)
            {
                Dispose(index, fact, TranslationOutcome.Unrecognized, TranslationRules.UnclaimedRuleId,
                    $"No registered system claims {input.Route.Locator ?? fact.SubjectId}", null);
                return null;
            }
            rule = TranslationRules.Find(fact.EventType);
            if (rule is null)
            {
                Unrecognized(index, input, system, TranslationRules.NoRuleId, $"No translation rule for {fact.EventType}");
                return null;
            }
            switch (rule.Action)
            {
                case RuleAction.Ignore:
                    Dispose(index, fact, TranslationOutcome.Ignored, rule.Id, rule.Description, null);
                    return null;
                case RuleAction.Unrecognized:
                    Unrecognized(index, input, system, rule.Id, rule.Description);
                    return null;
                default:
                    return system;
            }
        }

        private void Translate(int index, TranslationInput input, PlatformDefinition system, TranslationRule rule)
        {
            var draft = rule.Id switch
            {
                TranslationRules.ChangeProposed => Change(input, system, rule.Id, DomainEventTypes.ChangeProposed, "proposed", perFact: false),
                TranslationRules.ChangeUpdated => Change(input, system, rule.Id, DomainEventTypes.ChangeUpdated, "updated", perFact: true),
                TranslationRules.ChangeReviewed => Change(input, system, rule.Id, DomainEventTypes.ChangeReviewed, ReviewVerb(input.Fact.Outcome), perFact: true),
                TranslationRules.ChangeMerged => Change(input, system, rule.Id, DomainEventTypes.ChangeMerged, "merged", perFact: false),
                TranslationRules.ChangeAbandoned => Change(input, system, rule.Id, DomainEventTypes.ChangeAbandoned, "abandoned", perFact: false),
                TranslationRules.BuildStarted => BuildStarted(input, system, rule.Id),
                TranslationRules.BuildFinished => BuildFinished(input, system, rule.Id),
                TranslationRules.BuildStepStarted or TranslationRules.BuildStepCompleted => BuildStep(input, system, rule.Id),
                TranslationRules.BuildStepMetrics => BuildStepWithMetrics(input, system, rule.Id),
                TranslationRules.ArtifactPublished => Artifact(input, system, rule.Id),
                TranslationRules.ReleaseCreated => Release(input, system, rule.Id),
                TranslationRules.DeploymentQueued => Deployment(input, system, rule.Id, DomainEventTypes.DeploymentQueued, "queued", "queued"),
                TranslationRules.DeploymentStarted => Deployment(input, system, rule.Id, DomainEventTypes.DeploymentStarted, "started", "started"),
                TranslationRules.DeploymentSucceeded => Deployment(input, system, rule.Id, DomainEventTypes.DeploymentSucceeded, "succeeded", "terminal"),
                TranslationRules.DeploymentFailed => Deployment(input, system, rule.Id, DomainEventTypes.DeploymentFailed, "failed", "terminal"),
                TranslationRules.DeploymentCanceled => DeploymentCanceled(input, system, rule.Id),
                TranslationRules.SignOffWaiting or TranslationRules.SignOffAnswered => SignOff(input, system, rule.Id),
                TranslationRules.DeploymentStep => DeploymentStep(input, system),
                TranslationRules.WorkItemOpened => WorkItem(input, system, rule.Id, DomainEventTypes.WorkItemOpened, "opened"),
                TranslationRules.WorkItemClosed => WorkItem(input, system, rule.Id, DomainEventTypes.WorkItemClosed, "closed"),
                _ => TwinFact(input, system, rule.Id)
            };
            if (draft is null)
            {
                Dispose(index, input.Fact, TranslationOutcome.Ignored, rule.Id, IgnoreReason(input.Fact, rule), null);
                return;
            }
            Record(index, input.Fact, draft.Value.Item1, draft.Value.Item2);
        }

        /// <summary>Rules over the twin's own facts, kept out of the vendor dispatch above.</summary>
        private static (DomainEvent Event, string LogicalKey)? TwinFact(TranslationInput input, PlatformDefinition system, string ruleId)
            => ruleId == TranslationRules.PipelineShapeChanged ? PipelineShape(input, system, ruleId) : null;

        private static string IgnoreReason(ObservedEvent fact, TranslationRule rule) => rule.Id switch
        {
            TranslationRules.BuildFinished => $"Workflow run finished without a deciding conclusion ({fact.Outcome})",
            TranslationRules.BuildStepMetrics => $"Metrics check without a conclusion or a readable report ({fact.Outcome})",
            TranslationRules.DeploymentCanceled => "A canceled task that is not a deployment",
            _ => $"Rule {rule.Id} found no domain meaning in this fact"
        };

        // ---------------- Change ----------------

        private static (DomainEvent Event, string LogicalKey)? Change(TranslationInput input, PlatformDefinition system, string ruleId, string type, string verb, bool perFact)
        {
            var fact = input.Fact;
            var (repo, pr) = RepositoryAndNumber(fact.SubjectId, '#');
            var number = input.Keys.PullRequest ?? (int)pr;
            var deployable = GitHubDeployable(input, system);
            var logical = perFact ? $"change:{repo}#{number}:{type}:{fact.IdempotencyKey}" : $"change:{repo}#{number}:{type}";
            return (Base(input, system, ruleId, type, logical) with
            {
                Title = $"{deployable.Label}: change #{number} {verb}",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                PullRequest = number,
                Commit = Commit(input),
                Outcome = type == DomainEventTypes.ChangeReviewed ? ReviewVerb(fact.Outcome) : null
            }, logical);
        }

        private static string ReviewVerb(EventOutcome outcome) => outcome switch
        {
            EventOutcome.Success => "approved",
            EventOutcome.Failure => "changes requested",
            _ => "commented"
        };

        // ---------------- Build ----------------

        private static (DomainEvent, string)? BuildStarted(TranslationInput input, PlatformDefinition system, string ruleId)
        {
            var buildId = BuildId(input);
            var deployable = GitHubDeployable(input, system);
            var logical = $"build:{buildId}:started";
            return (Base(input, system, ruleId, DomainEventTypes.BuildStarted, logical) with
            {
                Title = $"{deployable.Label} build started{ShortSha(Commit(input))}",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                BuildId = buildId,
                Commit = Commit(input),
                PullRequest = input.Keys.PullRequest,
                StepName = input.Keys.WorkflowName,
                Outcome = StepOutcomes.Running
            }, logical);
        }

        private static (DomainEvent, string)? BuildFinished(TranslationInput input, PlatformDefinition system, string ruleId)
        {
            var (type, verb, outcome) = input.Fact.Outcome switch
            {
                EventOutcome.Success => (DomainEventTypes.BuildSucceeded, "succeeded", StepOutcomes.Passed),
                EventOutcome.Failure or EventOutcome.Error => (DomainEventTypes.BuildFailed, "failed", StepOutcomes.Failed),
                EventOutcome.Canceled => (DomainEventTypes.BuildCanceled, "canceled", StepOutcomes.Canceled),
                _ => (null, null, null)
            };
            if (type is null)
            {
                return null;
            }
            var buildId = BuildId(input);
            var deployable = GitHubDeployable(input, system);
            var logical = $"build:{buildId}:finished";
            var started = input.Keys.RunStartedAt;
            return (Base(input, system, ruleId, type, logical) with
            {
                Title = $"{deployable.Label} build {verb}{ShortSha(Commit(input))}",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                BuildId = buildId,
                Commit = Commit(input),
                PullRequest = input.Keys.PullRequest,
                StepName = input.Keys.WorkflowName,
                Outcome = outcome,
                DurationSeconds = started is { } s && input.Fact.OccurredAt >= s ? (input.Fact.OccurredAt - s).TotalSeconds : null
            }, logical);
        }

        private static (DomainEvent, string)? BuildStep(TranslationInput input, PlatformDefinition system, string ruleId)
        {
            var fact = input.Fact;
            var completed = ruleId == TranslationRules.BuildStepCompleted;
            var (repo, jobId) = RepositoryAndNumber(fact.SubjectId.Replace(":job:", "#", StringComparison.Ordinal), '#');
            var name = input.Keys.StepName ?? $"job {jobId}";
            var outcome = !completed ? StepOutcomes.Running : fact.Outcome switch
            {
                EventOutcome.Success => StepOutcomes.Passed,
                EventOutcome.Failure or EventOutcome.Error => StepOutcomes.Failed,
                EventOutcome.Canceled => StepOutcomes.Canceled,
                EventOutcome.Skipped => StepOutcomes.Skipped,
                _ => StepOutcomes.Running
            };
            var deployable = GitHubDeployable(input, system);
            var logical = $"step:{repo}:{input.Keys.JobId ?? jobId}:{(completed ? "completed" : "started")}";
            var keys = input.Keys;
            return (Base(input, system, ruleId, completed ? DomainEventTypes.BuildStepCompleted : DomainEventTypes.BuildStepStarted, logical) with
            {
                Title = $"{deployable.Label} build step '{name}' {outcome}",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                BuildId = keys.RunId is { } run ? $"{repo}:run:{run}:{keys.RunAttempt ?? 1}" : null,
                Commit = Commit(input),
                StepName = name,
                StepKind = TranslationRules.ClassifyBuildStep(name),
                Outcome = outcome,
                DurationSeconds = completed && keys.StepStartedAt is { } s && keys.StepCompletedAt is { } c && c >= s ? (c - s).TotalSeconds : null
            }, logical);
        }

        /// <summary>A metrics check (#83): a completed build step of its build, carrying the step's numbers.</summary>
        private static (DomainEvent, string)? BuildStepWithMetrics(TranslationInput input, PlatformDefinition system, string ruleId)
        {
            var keys = input.Keys;
            if (keys.Metrics is not { } metrics || string.IsNullOrEmpty(keys.StepName))
            {
                return null;
            }
            var fact = input.Fact;
            var repo = fact.SubjectId.Split(':')[0];
            var outcome = fact.Outcome switch
            {
                EventOutcome.Success => StepOutcomes.Passed,
                EventOutcome.Failure or EventOutcome.Error => StepOutcomes.Failed,
                EventOutcome.Canceled => StepOutcomes.Canceled,
                EventOutcome.Skipped => StepOutcomes.Skipped,
                _ => null
            };
            if (outcome is null)
            {
                return null;
            }
            var deployable = GitHubDeployable(input, system);
            var buildId = keys.RunId is { } run ? $"{repo}:run:{run}:{keys.RunAttempt ?? 1}" : null;
            var logical = $"metrics:{fact.SubjectId}";
            return (Base(input, system, ruleId, DomainEventTypes.BuildStepCompleted, logical) with
            {
                Title = $"{deployable.Label} build step '{keys.StepName}' {outcome}: {metrics.Describe()}",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                BuildId = buildId,
                Commit = Commit(input),
                StepName = keys.StepName,
                StepKind = metrics.StepKind,
                Outcome = outcome,
                Metrics = metrics,
                DurationSeconds = keys.StepStartedAt is { } s && keys.StepCompletedAt is { } c && c > s ? (c - s).TotalSeconds : null
            }, logical);
        }

        private static string BuildId(TranslationInput input)
        {
            var (repo, run) = RepositoryAndNumber(input.Fact.SubjectId.Replace(":run:", "#", StringComparison.Ordinal), '#');
            return $"{repo}:run:{input.Keys.RunId ?? run}:{input.Keys.RunAttempt ?? 1}";
        }

        private static (DomainEvent, string)? Artifact(TranslationInput input, PlatformDefinition system, string ruleId)
        {
            var fact = input.Fact;
            var deployable = fact.Source == EventSourceKind.GitHub ? GitHubDeployable(input, system) : OctopusDeployable(fact, system);
            var version = VersionOf(fact) ?? AfterLast(fact.SubjectId, ':');
            var logical = $"artifact:{deployable.PipelineId ?? fact.SubjectId}:{version}";
            return (Base(input, system, ruleId, DomainEventTypes.ArtifactPublished, logical) with
            {
                Title = $"{deployable.Label} {version} published",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                Version = version
            }, logical);
        }

        // ---------------- Release and deploy ----------------

        private static (DomainEvent, string)? Release(TranslationInput input, PlatformDefinition system, string ruleId)
        {
            var fact = input.Fact;
            var deployable = OctopusDeployable(fact, system);
            var version = VersionOf(fact);
            var logical = $"release:{fact.SubjectId}";
            return (Base(input, system, ruleId, DomainEventTypes.ReleaseCreated, logical) with
            {
                Title = $"{deployable.Label} release {version ?? fact.SubjectId} created",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                Version = version
            }, logical);
        }

        private static (DomainEvent, string)? DeploymentCanceled(TranslationInput input, PlatformDefinition system, string ruleId)
            => DeploymentIdOf(input.Fact) is null && input.Fact.EventType == "twin.octopus.task.canceled"
                ? null
                : Deployment(input, system, ruleId, DomainEventTypes.DeploymentCanceled, "canceled", "terminal");

        private static (DomainEvent, string)? Deployment(TranslationInput input, PlatformDefinition system, string ruleId, string type, string verb, string phase)
        {
            var fact = input.Fact;
            var deployable = OctopusDeployable(fact, system);
            var stage = Stage(fact.StageName, system);
            var version = VersionOf(fact);
            var deploymentId = DeploymentIdOf(fact);
            var logical = $"deploy:{deploymentId ?? fact.IdempotencyKey}:{phase}";
            return (Base(input, system, ruleId, type, logical) with
            {
                Title = $"{deployable.Label} {version ?? "release"} deployment to {Label(stage)} {verb}",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                Stage = stage,
                Version = version,
                DeploymentId = deploymentId,
                Outcome = verb
            }, logical);
        }

        private static (DomainEvent, string)? SignOff(TranslationInput input, PlatformDefinition system, string ruleId)
        {
            var fact = input.Fact;
            var answered = ruleId == TranslationRules.SignOffAnswered;
            var deployable = OctopusDeployable(fact, system);
            var stage = Stage(fact.StageName, system);
            var version = VersionOf(fact);
            var deploymentId = DeploymentIdOf(fact);
            var logical = $"signoff:{deploymentId ?? fact.IdempotencyKey}:{(answered ? "answered" : "waiting")}";
            var subject = $"{deployable.Label} {version ?? "release"}";
            return (Base(input, system, ruleId, answered ? DomainEventTypes.DeploymentStepCompleted : DomainEventTypes.DeploymentStepStarted, logical) with
            {
                Title = answered
                    ? $"{Label(stage)} sign-off answered by {fact.Actor ?? "someone"} for {subject}"
                    : $"{Label(stage)} sign-off waiting for {subject}",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                Stage = stage,
                Version = version,
                DeploymentId = deploymentId,
                StepName = "Sign-off",
                StepKind = StepKinds.SignOffGate,
                Outcome = answered ? StepOutcomes.Answered : StepOutcomes.Waiting
            }, logical);
        }

        /// <summary>
        /// One finished deployment step from Octopus task details (#82). Its kind is the discovered process step's kind (#80).
        /// A passed sign-off step is the sign-off answer itself, so it shares that event (and its "answered by").
        /// </summary>
        private static string DeploymentStepOutcome(EventOutcome outcome) => outcome switch
        {
            EventOutcome.Success => StepOutcomes.Passed,
            EventOutcome.Failure or EventOutcome.Error => StepOutcomes.Failed,
            EventOutcome.Skipped => StepOutcomes.Skipped,
            EventOutcome.Canceled => StepOutcomes.Canceled,
            _ => StepOutcomes.Running
        };

        /// <summary>How a step's outcome reads ("passed with warnings") and its number and warning, when task details report them.</summary>
        private static (string Shown, DeploymentStepMetrics? Metrics) StepMetricsOf(FactKeys keys, string outcome)
        {
            var warning = keys.StepWarning == true;
            var shown = warning && outcome == StepOutcomes.Passed ? "passed with warnings" : outcome;
            return (shown, keys.StepNumber is null && keys.StepWarning is null ? null : new DeploymentStepMetrics(keys.StepNumber, warning));
        }

        private (DomainEvent, string)? DeploymentStep(TranslationInput input, PlatformDefinition system)
        {
            var fact = input.Fact;
            var deploymentId = DeploymentIdOf(fact);
            var name = input.Keys.StepName;
            if (deploymentId is null || string.IsNullOrWhiteSpace(name))
            {
                return null;
            }
            var deployable = OctopusDeployable(fact, system);
            var kind = ShapeStep(system, deployable.PipelineId, name)?.Kind ?? DeploymentStepKinds.Classify(name, null, null);
            if (kind == DeploymentStepKinds.SignOffGate && fact.Outcome == EventOutcome.Success)
            {
                return SignOff(input, system, TranslationRules.SignOffAnswered);
            }
            var outcome = DeploymentStepOutcome(fact.Outcome);
            var stage = Stage(fact.StageName, system);
            var version = VersionOf(fact);
            var logical = $"deploystep:{deploymentId}:{AfterLast(fact.SourceEventId, '/')}";
            var keys = input.Keys;
            var (shown, metrics) = StepMetricsOf(keys, outcome);
            return (Base(input, system, TranslationRules.DeploymentStep, DomainEventTypes.DeploymentStepCompleted, logical) with
            {
                Title = $"{deployable.Label} {version ?? "release"} deployment to {Label(stage)}: step '{name}' {shown}",
                DeploymentMetrics = metrics,
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                Stage = stage,
                Version = version,
                DeploymentId = deploymentId,
                StepName = name,
                StepKind = kind,
                Outcome = outcome,
                DurationSeconds = keys.StepStartedAt is { } s && keys.StepCompletedAt is { } c && c >= s ? (c - s).TotalSeconds : null
            }, logical);
        }

        // ---------------- Infrastructure ----------------

        private sealed record DeploymentWindow(string SystemId, string? PipelineId, string? Stage, DateTimeOffset From, DateTimeOffset Until, string EventId);

        private List<DeploymentWindow> DeploymentWindows()
            => _order.Select(id => _events[id])
                .Where(e => e.DeploymentId is not null && e.StepKind is null)
                .GroupBy(e => (e.SystemId, e.DeploymentId))
                .Select(g =>
                {
                    var from = g.Min(e => e.OccurredAt);
                    var terminal = g.Where(IsDeploymentTerminal).OrderBy(e => e.OccurredAt).FirstOrDefault();
                    var anchor = terminal ?? g.OrderByDescending(e => e.OccurredAt).First();
                    var until = terminal is null ? from + OpenDeploymentHorizon : terminal.OccurredAt + window;
                    return new DeploymentWindow(g.Key.SystemId, anchor.PipelineId, anchor.Stage, from - EarlyChangeAllowance, until, anchor.Id);
                })
                .ToList();

        private static bool IsDeploymentTerminal(DomainEvent e)
            => e.Type is DomainEventTypes.DeploymentSucceeded or DomainEventTypes.DeploymentFailed or DomainEventTypes.DeploymentCanceled;

        private void ExplainInfrastructure(int index, TranslationInput input, PlatformDefinition system, TranslationRule rule, List<DeploymentWindow> deployments)
        {
            var fact = input.Fact;
            var owner = AzureOwner(input, system);
            var stage = Stage(owner.Stage, system);
            var pipelineId = Declares(system, owner.PipelineId) ? owner.PipelineId : null;
            var match = deployments
                .Where(d => d.SystemId == system.SystemSlug
                    && d.Stage is not null && string.Equals(d.Stage, stage, StringComparison.OrdinalIgnoreCase)
                    && fact.OccurredAt >= d.From && fact.OccurredAt <= d.Until
                    && (rule.Id != TranslationRules.RevisionChanged || pipelineId is null || d.PipelineId is null || d.PipelineId == pipelineId))
                .OrderBy(d => d.From)
                .ThenBy(d => d.EventId, StringComparer.Ordinal)
                .FirstOrDefault();
            if (match is null)
            {
                Unrecognized(index, input, system, rule.Id, $"{rule.Description}: no deployment to {Label(stage)} explains it");
                return;
            }
            var ev = _events[match.EventId];
            _events[match.EventId] = WithEvidence(ev, fact);
            if (rule.Id == TranslationRules.RevisionChanged)
            {
                _revisionSeen.Add(match.EventId);
            }
            Dispose(index, fact, TranslationOutcome.Correlated, rule.Id, $"Part of deployment {ev.DeploymentId}", match.EventId);
        }

        private void Unrecognized(int index, TranslationInput input, PlatformDefinition system, string ruleId, string reason)
        {
            var fact = input.Fact;
            var logical = $"unrecognized:{fact.IdempotencyKey}";
            var owner = fact.Source == EventSourceKind.Azure ? AzureOwner(input, system) : new AzureResourceOwner(fact.PipelineId ?? "", fact.DeployableName, fact.StageName);
            var stage = string.IsNullOrWhiteSpace(owner.Stage) ? null : Stage(owner.Stage, system);
            var subject = input.Keys.ResourceId is { } id ? AfterLast(id, '/') : fact.SubjectId;
            var deployable = fact.Source == EventSourceKind.Azure && Declares(system, owner.PipelineId) ? Named(system, owner.PipelineId, owner.Deployable) : default;
            var ev = Base(input, system, ruleId, DomainEventTypes.UnrecognizedInfrastructureChange, logical) with
            {
                Title = $"Unrecognized infrastructure change: {subject} ({fact.Predicate}) by {fact.Actor ?? "unknown"}",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                Stage = stage,
                StepName = subject,
                Outcome = reason
            };
            Record(index, fact, ev, logical, TranslationOutcome.Unrecognized, reason);
        }

        // ---------------- Correlated events ----------------

        private void AddPromotions()
        {
            var succeeded = _order.Select(id => _events[id]).Where(e => e.Type == DomainEventTypes.DeploymentSucceeded && e.Version is not null && e.Stage is not null).ToList();
            foreach (var arrival in succeeded.OrderBy(e => e.OccurredAt).ThenBy(e => e.Id, StringComparer.Ordinal))
            {
                var system = registry.Find(arrival.SystemId);
                var previous = system is null ? null : PreviousStage(system, arrival.Stage!);
                if (previous is null)
                {
                    continue;
                }
                var origin = succeeded
                    .Where(e => e.SystemId == arrival.SystemId && e.Version == arrival.Version
                        && string.Equals(e.Deployable, arrival.Deployable, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(e.Stage, previous, StringComparison.OrdinalIgnoreCase)
                        && e.OccurredAt <= arrival.OccurredAt)
                    .OrderBy(e => e.OccurredAt)
                    .FirstOrDefault();
                if (origin is null)
                {
                    continue;
                }
                var logical = $"promote:{arrival.Deployable}:{arrival.Version}:{arrival.Stage}";
                var id = EventId(TranslationRules.ReleasePromoted, arrival.SystemId, logical);
                if (_events.ContainsKey(id))
                {
                    continue;
                }
                _events[id] = arrival with
                {
                    Id = id,
                    Type = DomainEventTypes.ReleasePromoted,
                    RuleId = TranslationRules.ReleasePromoted,
                    Title = $"{arrival.Deployable ?? "Release"} {arrival.Version} promoted to {Label(arrival.Stage)}",
                    Outcome = $"from {Label(previous)}",
                    EvidenceKeys = [.. origin.EvidenceKeys.Concat(arrival.EvidenceKeys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                    EvidenceEventIds = [.. origin.EvidenceEventIds.Concat(arrival.EvidenceEventIds).Distinct().Order()]
                };
                _order.Add(id);
            }
        }

        private static string? PreviousStage(PlatformDefinition system, string stage)
        {
            var names = system.DeliveryStageNames;
            var at = names.ToList().FindIndex(n => n.Equals(stage, StringComparison.OrdinalIgnoreCase));
            return at > 0 ? names[at - 1] : null;
        }

        private void AddDecidingSteps()
        {
            var all = _order.Select(id => _events[id]).ToList();
            var buildSteps = all.Where(e => e.Type == DomainEventTypes.BuildStepCompleted && e.BuildId is not null).ToLookup(e => (e.SystemId, e.BuildId));
            var deploySteps = all.Where(e => e.Type == DomainEventTypes.DeploymentStepCompleted && e.DeploymentId is not null).ToLookup(e => (e.SystemId, e.DeploymentId));
            foreach (var ev in all)
            {
                IEnumerable<DomainEvent>? steps = ev.Type switch
                {
                    DomainEventTypes.BuildFailed => buildSteps[(ev.SystemId, ev.BuildId)].Where(s => s.Outcome == StepOutcomes.Failed),
                    DomainEventTypes.BuildSucceeded => buildSteps[(ev.SystemId, ev.BuildId)].Where(s => s.Outcome == StepOutcomes.Passed),
                    DomainEventTypes.DeploymentFailed => deploySteps[(ev.SystemId, ev.DeploymentId)].Where(s => s.Outcome == StepOutcomes.Failed),
                    DomainEventTypes.DeploymentSucceeded => deploySteps[(ev.SystemId, ev.DeploymentId)].Where(s => s.Outcome is StepOutcomes.Passed or StepOutcomes.Answered),
                    _ => null
                };
                var names = steps?.Select(s => s.StepName!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                if (names is { Count: > 0 })
                {
                    var title = ev.Type is DomainEventTypes.BuildFailed or DomainEventTypes.DeploymentFailed ? $"{ev.Title} at {string.Join(", ", names)}" : ev.Title;
                    _events[ev.Id] = ev with { DecidingSteps = names, Title = title };
                }
            }
        }

        // ---------------- Bookkeeping ----------------

        private void Record(int index, ObservedEvent fact, DomainEvent draft, string logicalKey, TranslationOutcome outcome = TranslationOutcome.Translated, string? reason = null)
        {
            if (_events.TryGetValue(draft.Id, out var existing))
            {
                // The sign-off answer names who answered; the sign-off step from task details does not. Keep the named one.
                var keep = existing.RuleId == TranslationRules.SignOffAnswered && IsAutomationActor(existing.Actor) && !IsAutomationActor(draft.Actor)
                    ? draft with { EvidenceKeys = existing.EvidenceKeys, EvidenceEventIds = existing.EvidenceEventIds }
                    : existing;
                _events[draft.Id] = WithEvidence(keep, fact);
                Dispose(index, fact, outcome == TranslationOutcome.Unrecognized ? outcome : TranslationOutcome.Correlated, draft.RuleId,
                    reason ?? $"Further evidence of {logicalKey}", draft.Id);
                return;
            }
            _events[draft.Id] = draft;
            _order.Add(draft.Id);
            Dispose(index, fact, outcome, draft.RuleId, reason, draft.Id);
        }

        private static bool IsAutomationActor(string? actor) => string.IsNullOrWhiteSpace(actor) || actor == "system";

        private static DomainEvent WithEvidence(DomainEvent ev, ObservedEvent fact)
            => ev.EvidenceKeys.Contains(fact.IdempotencyKey, StringComparer.Ordinal) ? ev : ev with
            {
                EvidenceKeys = [.. ev.EvidenceKeys.Append(fact.IdempotencyKey).Order(StringComparer.Ordinal)],
                EvidenceEventIds = fact.Id > 0 ? [.. ev.EvidenceEventIds.Append(fact.Id).Distinct().Order()] : ev.EvidenceEventIds
            };

        private void Dispose(int index, ObservedEvent fact, TranslationOutcome outcome, string ruleId, string? reason, string? eventId)
            => _dispositions[index] = new FactDisposition(fact.IdempotencyKey, fact.Id, outcome, ruleId, reason, eventId);

        private static DomainEvent Base(TranslationInput input, PlatformDefinition system, string ruleId, string type, string logicalKey)
        {
            var fact = input.Fact;
            return new DomainEvent
            {
                Id = EventId(ruleId, system.SystemSlug, logicalKey),
                Type = type,
                Title = type,
                SystemId = system.SystemSlug,
                RuleId = ruleId,
                OccurredAt = fact.OccurredAt,
                RepositoryId = input.Route.RepositoryId,
                Actor = fact.Actor,
                EvidenceKeys = [fact.IdempotencyKey],
                EvidenceEventIds = fact.Id > 0 ? [fact.Id] : []
            };
        }

        // ---------------- Naming from the system's definition ----------------

        private readonly record struct Deployable(string? PipelineId, string? Name)
        {
            public string Label => Name ?? "Unknown deployable";
        }

        private static Deployable GitHubDeployable(TranslationInput input, PlatformDefinition system)
        {
            var repository = input.Route.RepositoryId is { } r ? AfterLast(r, '/') : input.Fact.SubjectId.Split(':', '#')[0];
            var pipelineId = system.RepositoryPipelines.TryGetValue(repository, out var p) ? p
                : system.Pipelines.FirstOrDefault(d => d.Repository.Equals(repository, StringComparison.OrdinalIgnoreCase))?.Id
                ?? input.Route.PipelineId;
            return Named(system, pipelineId, repository);
        }

        private static Deployable OctopusDeployable(ObservedEvent fact, PlatformDefinition system)
        {
            // Step 1 resolved the project from its document id when the fact names one; prefer that over the message.
            var resolved = Declares(system, fact.PipelineId) && !string.Equals(fact.PipelineId, system.DefaultPipelineId, StringComparison.OrdinalIgnoreCase)
                ? fact.PipelineId
                : null;
            var pipelineId = resolved
                ?? OctopusProjects(system).FirstOrDefault(k => PlatformDefinition.NamesToken(fact.Summary, k.Project)).PipelineId
                ?? (Declares(system, fact.PipelineId) ? fact.PipelineId : null);
            return Named(system, pipelineId, fact.DeployableName);
        }

        /// <summary>Octopus project slugs the system declares (explicit map first, then each pipeline's project), longest first so "x-runtime" beats "x".</summary>
        private static IEnumerable<(string Project, string? PipelineId)> OctopusProjects(PlatformDefinition system)
            => system.OctopusProjectPipelines.Select(kv => (kv.Key, (string?)kv.Value))
                .Concat(system.Pipelines.Where(p => !string.IsNullOrWhiteSpace(p.OctopusProjectSlug)).Select(p => (p.OctopusProjectSlug!, (string?)p.Id)))
                .DistinctBy(x => x.Item1, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(x => x.Item1.Length)
                .ThenBy(x => x.Item1, StringComparer.Ordinal);

        /// <summary>
        /// Who an Azure fact's resource belongs to, re-resolved from its step-1 keys through the system's rules (ADR-050), so rows
        /// journaled before a rule change are judged by today's rules. A revision fact (no resource id) resolves its pipeline from the
        /// Container App name and keeps the stage step 1 read from the resource's tags. Without either, the stored row values stand.
        /// </summary>
        private static AzureResourceOwner AzureOwner(TranslationInput input, PlatformDefinition system)
        {
            var fact = input.Fact;
            if (input.Keys.ResourceId is { } resourceId)
            {
                return system.ResolveAzureResource(AfterLast(resourceId.TrimEnd('/'), '/'), input.Keys.ResourceGroup);
            }
            if (fact.SubjectType == "containerAppRevision" && fact.SubjectId.Split('/')[0] is { Length: > 0 } app)
            {
                return system.ResolveAzureResource(app, input.Keys.ResourceGroup) with { Stage = fact.StageName };
            }
            return new AzureResourceOwner(fact.PipelineId ?? string.Empty, fact.DeployableName, fact.StageName);
        }

        private bool IsTwinAzureFact(TranslationInput input)
        {
            if (input.Fact.Source != EventSourceKind.Azure)
            {
                return false;
            }
            var system = input.Route.Scope == FactScope.System ? registry.Find(input.Route.SystemId) : null;
            return system is null
                ? registry.IsTwinPipeline(input.Fact.PipelineId)
                : registry.IsTwinPipeline(AzureOwner(input, system).PipelineId);
        }

        private static Deployable Named(PlatformDefinition system, string? pipelineId, string? fallback)
        {
            var pipeline = system.Pipelines.FirstOrDefault(p => p.Id.Equals(pipelineId, StringComparison.OrdinalIgnoreCase));
            return new Deployable(pipeline?.Id ?? pipelineId, pipeline?.Name ?? fallback);
        }

        private static bool Declares(PlatformDefinition system, string? pipelineId)
            => !string.IsNullOrWhiteSpace(pipelineId) && system.Pipelines.Exists(p => p.Id.Equals(pipelineId, StringComparison.OrdinalIgnoreCase));

        private static string? Stage(string? stageName, PlatformDefinition system)
            => string.IsNullOrWhiteSpace(stageName) ? null
                : system.Stages.FirstOrDefault(s => s.Name.Equals(stageName, StringComparison.OrdinalIgnoreCase))?.Name ?? stageName;

        private static string Label(string? stage) => stage is null ? "an unknown stage" : StageLabel(stage);

        private static string? VersionOf(ObservedEvent fact)
        {
            var match = ReleaseVersion().Match(fact.Summary);
            return match.Success ? match.Groups["v"].Value.TrimEnd('.') : null;
        }

        private static string? DeploymentIdOf(ObservedEvent fact)
            => fact.SubjectId.StartsWith("Deployments-", StringComparison.OrdinalIgnoreCase) ? fact.SubjectId : null;

        private static string? Commit(TranslationInput input)
            => input.Keys.Commit ?? (input.Fact.ChainId is { } c && c.StartsWith("sha:", StringComparison.Ordinal) ? c[4..] : null);

        private static string ShortSha(string? sha) => string.IsNullOrEmpty(sha) ? "" : $" ({sha[..Math.Min(7, sha.Length)]})";

        private static (string Repository, long Number) RepositoryAndNumber(string subject, char separator)
        {
            var at = subject.LastIndexOf(separator);
            return at < 0
                ? (subject, 0)
                : (subject[..at], long.TryParse(subject[(at + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0);
        }

        private static string AfterLast(string value, char separator)
        {
            var at = value.LastIndexOf(separator);
            return at < 0 ? value : value[(at + 1)..];
        }
    }
}
