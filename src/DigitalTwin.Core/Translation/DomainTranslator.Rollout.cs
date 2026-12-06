using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Core.Translation;

public static partial class DomainTranslator
{
    /// <summary>How long a stage must stay free of failed health probes after a deployment before it counts as rolled out.</summary>
    public static readonly TimeSpan HealthWindow = TimeSpan.FromMinutes(15);

    /// <summary>Failed probes closer together than this belong to one unhealthy episode; this long without one means recovered.</summary>
    public static readonly TimeSpan EpisodeGap = TimeSpan.FromMinutes(10);

    private sealed partial class Session
    {
        private readonly HashSet<string> _revisionSeen = new(StringComparer.Ordinal);

        private sealed record HealthEpisode(string SystemId, string? Stage, string? PipelineId, DateTimeOffset From, DateTimeOffset Until, string EventId);

        // ---------------- Work ----------------

        private static (DomainEvent, string)? WorkItem(TranslationInput input, PlatformDefinition system, string ruleId, string type, string verb)
        {
            var fact = input.Fact;
            var (repo, number) = RepositoryAndNumber(fact.SubjectId, '#');
            if (number == 0)
            {
                return null;
            }
            var deployable = GitHubDeployable(input, system);
            var logical = $"work:{repo}#{number}:{verb}";
            return (Base(input, system, ruleId, type, logical) with
            {
                Title = $"{deployable.Label}: work item #{number} {verb}",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                StepName = $"#{number}",
                Outcome = verb
            }, logical);
        }

        // ---------------- Health ----------------

        /// <summary>
        /// Failed health probes become unhealthy episodes per system, stage and deployable: one StageUnhealthy at the first
        /// failure (naming the deployment just before it, if any) and one StageRecovered once no probe has failed for
        /// <see cref="EpisodeGap"/> by <c>asOf</c>. Every probe fact is evidence of its episode.
        /// </summary>
        private List<HealthEpisode> AddHealthEpisodes(List<(int Index, TranslationInput Input, PlatformDefinition System)> incidents)
        {
            var episodes = new List<HealthEpisode>();
            var groups = incidents
                .GroupBy(i => (i.System.SystemSlug, Stage: Stage(i.Input.Fact.StageName, i.System), Pipeline: i.Input.Fact.PipelineId))
                .OrderBy(g => g.Key.SystemSlug, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Stage, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Pipeline, StringComparer.Ordinal);
            foreach (var group in groups)
            {
                var run = new List<(int Index, TranslationInput Input, PlatformDefinition System)>();
                foreach (var item in group.OrderBy(i => i.Input.Fact.OccurredAt).ThenBy(i => i.Input.Fact.IdempotencyKey, StringComparer.Ordinal))
                {
                    if (run.Count > 0 && item.Input.Fact.OccurredAt - run[^1].Input.Fact.OccurredAt >= EpisodeGap)
                    {
                        episodes.Add(Episode(run));
                        run = [];
                    }
                    run.Add(item);
                }
                if (run.Count > 0)
                {
                    episodes.Add(Episode(run));
                }
            }
            return episodes;
        }

        private HealthEpisode Episode(List<(int Index, TranslationInput Input, PlatformDefinition System)> run)
        {
            var (firstIndex, first, system) = run[0];
            var fact = first.Fact;
            var stage = Stage(fact.StageName, system);
            var deployable = Named(system, fact.PipelineId, fact.DeployableName);
            var last = run[^1].Input.Fact.OccurredAt;
            var suspect = _order.Select(id => _events[id])
                .Where(e => e.SystemId == system.SystemSlug && e.Type == DomainEventTypes.DeploymentSucceeded
                    && string.Equals(e.Stage, stage, StringComparison.OrdinalIgnoreCase)
                    && e.OccurredAt <= fact.OccurredAt && fact.OccurredAt - e.OccurredAt <= HealthWindow)
                .OrderByDescending(e => e.OccurredAt)
                .ThenBy(e => e.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            var logical = $"health:{deployable.PipelineId ?? deployable.Name}@{stage}:{fact.IdempotencyKey}";
            var unhealthy = Base(first, system, TranslationRules.HealthIncident, DomainEventTypes.StageUnhealthy, logical) with
            {
                Title = $"{deployable.Label} in {Label(stage)} unhealthy{(suspect is null ? "" : $" after the {suspect.Version ?? "latest"} deployment")}",
                PipelineId = deployable.PipelineId,
                Deployable = deployable.Name,
                Stage = stage,
                Version = suspect?.Version,
                DeploymentId = suspect?.DeploymentId,
                Outcome = $"{run.Count} failed health probe(s)"
            };
            Record(firstIndex, fact, unhealthy, logical);
            foreach (var (index, input, _) in run.Skip(1))
            {
                Record(index, input.Fact, unhealthy, logical);
            }

            if (asOf - last >= EpisodeGap)
            {
                var recoveredLogical = $"{logical}:recovered";
                var recovered = unhealthy with
                {
                    Id = EventId(TranslationRules.StageRecovered, system.SystemSlug, recoveredLogical),
                    Type = DomainEventTypes.StageRecovered,
                    RuleId = TranslationRules.StageRecovered,
                    OccurredAt = last + EpisodeGap,
                    Title = $"{deployable.Label} in {Label(stage)} recovered",
                    Outcome = $"no failed health probe since {last:HH:mm} UTC",
                    DurationSeconds = (last + EpisodeGap - fact.OccurredAt).TotalSeconds,
                    EvidenceKeys = _events[unhealthy.Id].EvidenceKeys,
                    EvidenceEventIds = _events[unhealthy.Id].EvidenceEventIds
                };
                _events[recovered.Id] = recovered;
                _order.Add(recovered.Id);
            }
            return new HealthEpisode(system.SystemSlug, stage, deployable.PipelineId, fact.OccurredAt, last, unhealthy.Id);
        }

        // ---------------- Rollout ----------------

        /// <summary>
        /// A successful deployment is RolledOut once its stage has had no unhealthy episode for <see cref="HealthWindow"/>
        /// after it (by <c>asOf</c>). Confidence is confirmed when a new Container App revision was also observed inside the
        /// deployment, partial when it was not. A deployment followed by an unhealthy episode is not rolled out: the
        /// StageUnhealthy event names it instead.
        /// </summary>
        /// <summary>The system's health window: its twin config override (ADR-062), else <see cref="HealthWindow"/>.</summary>
        private TimeSpan HealthWindowFor(string systemId) => healthWindows.GetValueOrDefault(systemId, HealthWindow);

        private void AddRollouts(List<HealthEpisode> episodes)
        {
            var succeeded = _order.Select(id => _events[id])
                .Where(e => e.Type == DomainEventTypes.DeploymentSucceeded && e.Stage is not null)
                .OrderBy(e => e.OccurredAt).ThenBy(e => e.Id, StringComparer.Ordinal)
                .ToList();
            foreach (var deployment in succeeded)
            {
                var healthWindow = HealthWindowFor(deployment.SystemId);
                var settledAt = deployment.OccurredAt + healthWindow;
                if (asOf < settledAt)
                {
                    continue;
                }
                var unhealthy = episodes.Any(e => e.SystemId == deployment.SystemId
                    && string.Equals(e.Stage, deployment.Stage, StringComparison.OrdinalIgnoreCase)
                    && (e.PipelineId is null || deployment.PipelineId is null || string.Equals(e.PipelineId, deployment.PipelineId, StringComparison.OrdinalIgnoreCase))
                    && e.Until >= deployment.OccurredAt && e.From <= settledAt);
                if (unhealthy)
                {
                    continue;
                }
                var confirmed = _revisionSeen.Contains(deployment.Id);
                // Keyed on the deployment event itself, which is already unique per system and deployment.
                var logical = $"rollout:{deployment.Id}";
                var id = EventId(TranslationRules.RolledOut, deployment.SystemId, logical);
                _events[id] = deployment with
                {
                    Id = id,
                    Type = DomainEventTypes.RolledOut,
                    RuleId = TranslationRules.RolledOut,
                    OccurredAt = settledAt,
                    Title = $"{deployment.Deployable ?? "Release"} {deployment.Version ?? ""} rolled out to {Label(deployment.Stage)}".Replace("  ", " ", StringComparison.Ordinal),
                    Confidence = confirmed ? RolloutConfidence.Confirmed : RolloutConfidence.Partial,
                    Outcome = confirmed
                        ? $"deployment succeeded, new revision observed, healthy for {healthWindow.TotalMinutes:0} minutes"
                        : $"deployment succeeded and healthy for {healthWindow.TotalMinutes:0} minutes; no new revision observed",
                    DecidingSteps = []
                };
                _order.Add(id);
            }
        }

        // ---------------- Done ----------------

        /// <summary>
        /// A rollout to the system's production stage is a ChangeDelivered when the release's provenance names its commit. The pull
        /// request comes from a ChangeMerged whose merge commit is that commit. Without provenance nothing is emitted: a delivery is
        /// never named without its commit (the RolledOut still stands). One delivery per commit: a redeploy is not a second one and
        /// a rollback to an older version is none. Commits between the previous production release and this one are not listed in v1 (ADR-050).
        /// </summary>
        private void AddDeliveries()
        {
            if (provenance.Count == 0)
            {
                return;
            }
            var commits = provenance.Where(p => !string.IsNullOrWhiteSpace(p.Commit))
                .GroupBy(p => DeliveryKey(p.SystemId, p.PipelineId, p.Version))
                .ToDictionary(g => g.Key, g => g.Select(p => p.Commit.Trim().ToLowerInvariant()).Order(StringComparer.Ordinal).First(), StringComparer.Ordinal);
            var events = _order.Select(id => _events[id]).ToList();
            var merges = events.Where(e => e is { Type: DomainEventTypes.ChangeMerged, Commit.Length: > 0 })
                .OrderBy(e => e.OccurredAt).ThenBy(e => e.Id, StringComparer.Ordinal)
                .ToList();
            var delivered = new HashSet<string>(StringComparer.Ordinal);
            var newest = new Dictionary<string, Version>(StringComparer.Ordinal);
            foreach (var rollout in ProductionRollouts(events))
            {
                var pipelineKey = $"{rollout.SystemId}:{rollout.PipelineId}".ToLowerInvariant();
                // A rollback to an older version is not a delivery, and a redeploy of a delivered commit is not a second one.
                if (IsRollback(newest, pipelineKey, rollout.Version)
                    || !commits.TryGetValue(DeliveryKey(rollout.SystemId, rollout.PipelineId!, rollout.Version!), out var commit)
                    || !delivered.Add($"{pipelineKey}:{commit}"))
                {
                    continue;
                }
                var merged = merges.FirstOrDefault(e => string.Equals(e.SystemId, rollout.SystemId, StringComparison.OrdinalIgnoreCase) && SameCommit(e.Commit!, commit));
                var delivery = Delivery(rollout, commit, merged, $"delivered:{pipelineKey}:{commit}", HealthWindowFor(rollout.SystemId));
                _events[delivery.Id] = delivery;
                _order.Add(delivery.Id);
            }
        }

        private List<DomainEvent> ProductionRollouts(IEnumerable<DomainEvent> events)
            => [.. events
                .Where(e => e is { Type: DomainEventTypes.RolledOut, Version: not null, PipelineId: not null }
                    && registry.Find(e.SystemId) is { } s && string.Equals(e.Stage, s.ProductionStage, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.OccurredAt).ThenBy(e => e.Id, StringComparer.Ordinal)];

        private static string DeliveryKey(string systemId, string pipelineId, string version)
            => $"{systemId}|{pipelineId}|{version}".ToLowerInvariant();

        /// <summary>True when an earlier production rollout of the pipeline had a newer version; records the newest version seen.</summary>
        private static bool IsRollback(Dictionary<string, Version> newest, string pipelineKey, string? version)
        {
            if (ParseVersion(version) is not { } parsed)
            {
                return false;
            }
            if (newest.TryGetValue(pipelineKey, out var top) && parsed < top)
            {
                return true;
            }
            newest[pipelineKey] = parsed;
            return false;
        }

        private static DomainEvent Delivery(DomainEvent rollout, string commit, DomainEvent? merged, string logical, TimeSpan healthWindow)
            => rollout with
            {
                Id = EventId(TranslationRules.ChangeDelivered, rollout.SystemId, logical),
                Type = DomainEventTypes.ChangeDelivered,
                RuleId = TranslationRules.ChangeDelivered,
                Commit = commit,
                PullRequest = merged?.PullRequest,
                RepositoryId = merged?.RepositoryId ?? rollout.RepositoryId,
                Title = $"{rollout.Deployable ?? "Release"} {rollout.Version}{ShortSha(commit)}{(merged?.PullRequest is { } pr ? $", change #{pr}," : "")} delivered to {Label(rollout.Stage)}",
                Outcome = $"rolled out to {Label(rollout.Stage)} and healthy for {healthWindow.TotalMinutes:0} minutes ({rollout.Confidence})",
                EvidenceKeys = merged is null ? rollout.EvidenceKeys : [.. rollout.EvidenceKeys.Concat(merged.EvidenceKeys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                EvidenceEventIds = merged is null ? rollout.EvidenceEventIds : [.. rollout.EvidenceEventIds.Concat(merged.EvidenceEventIds).Distinct().Order()]
            };

        /// <summary>A numeric release version (1.0.180), or null when the version is not one, in which case rollbacks are not detected.</summary>
        private static Version? ParseVersion(string? version)
            => Version.TryParse(version?.Split('-', '+')[0], out var parsed) ? parsed : null;

        /// <summary>Full SHAs must be equal; a short SHA (build information sometimes carries one) matches as a prefix.</summary>
        private static bool SameCommit(string a, string b)
            => a.Length >= 40 && b.Length >= 40
                ? string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
                : Math.Min(a.Length, b.Length) >= 7 && (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase));
    }
}
