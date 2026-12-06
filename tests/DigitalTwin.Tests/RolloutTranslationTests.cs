using System.Text.Json;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Normalization;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Systems;
using DigitalTwin.Core.Translation;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#75 slice 2: rollout with confidence, the health window (unhealthy and recovered episodes) and the Work phase.</summary>
public sealed class RolloutTranslationTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-29T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly SystemRouter Router = new(new SystemRegistry([PlatformDefinition.Cmdemo1()]));

    private static ObservedEvent ProdDeploy(DateTimeOffset at, string version = "1.0.180", string id = "Deployments-71")
        => TranslationFixtures.Octopus("DeploymentSucceeded", $"Deploy to Prod succeeded for cmdemo1-ui release {version} to Prod", id, "Prod", at);

    private static ObservedEvent Revision(DateTimeOffset at)
        => TranslationFixtures.Fact(EventSourceKind.Azure, "twin.azure.revision.changed", "ca-cmdemo1-prod-ui--abc", at, stage: "prod");

    private static ObservedEvent Probe(DateTimeOffset at, string stage = "prod", string deployable = "ui")
    {
        var key = $"probe-fail:{stage}:{deployable}:{at:yyyyMMddHHmm}";
        return new ObservedEvent
        {
            Id = Math.Abs(key.GetHashCode(StringComparison.Ordinal)) % 100000 + 1,
            EventId = key,
            IdempotencyKey = key,
            Source = EventSourceKind.Probe,
            SourceEventId = $"{stage}:{deployable}:{at:O}",
            EventType = "dev.cdevents.incident.detected",
            SubjectType = "service",
            SubjectId = $"{deployable}@{stage}",
            Predicate = "detected",
            OccurredAt = at,
            IngestedAt = at,
            Channel = IngestionChannel.Probe,
            PipelineId = "app-ui",
            StageName = stage,
            DeployableName = deployable,
            Actor = "twin-health-prober",
            Outcome = EventOutcome.Failure,
            Summary = $"{deployable} in {stage} failed health probe (503): unhealthy"
        };
    }

    private static TranslationResult Translate(DateTimeOffset asOf, params ObservedEvent[] facts)
        => DomainTranslator.Translate(facts.Select(f => new TranslationInput(f,
            f.Source == EventSourceKind.Azure ? FactRoute.ForSystem("cmdemo1", null, null, "cmdemo1") : Router.Route(f),
            ObservedFactKeys.Extract(f))), Router.Registry, asOf: asOf);

    private static TranslationResult Translate(DateTimeOffset asOf, IReadOnlyDictionary<string, TimeSpan> healthWindows, params ObservedEvent[] facts)
        => DomainTranslator.Translate(facts.Select(f => new TranslationInput(f,
            f.Source == EventSourceKind.Azure ? FactRoute.ForSystem("cmdemo1", null, null, "cmdemo1") : Router.Route(f),
            ObservedFactKeys.Extract(f))), Router.Registry, asOf: asOf, healthWindows: healthWindows);

    [Fact]
    public void AHealthWindowOverrideMakesTheTwinWaitThatLongBeforeTheRollout()
    {
        // #77 acceptance: cmdemo1's overrides set a 30 minute health window (ADR-062).
        var windows = new Dictionary<string, TimeSpan> { ["cmdemo1"] = TimeSpan.FromMinutes(30) };
        var facts = new[] { ProdDeploy(T0), Revision(T0.AddMinutes(1)) };

        Assert.DoesNotContain(Translate(T0.AddMinutes(20), windows, facts).Events, e => e.Type == DomainEventTypes.RolledOut);
        var rolled = Assert.Single(Translate(T0.AddMinutes(31), windows, facts).Events, e => e.Type == DomainEventTypes.RolledOut);
        Assert.Equal(T0.AddMinutes(30), rolled.OccurredAt);
        Assert.Contains("healthy for 30 minutes", rolled.Outcome, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnhealthyProbeInsideTheOverriddenWindowStopsTheRollout()
    {
        var windows = new Dictionary<string, TimeSpan> { ["cmdemo1"] = TimeSpan.FromMinutes(30) };
        var facts = new[] { ProdDeploy(T0), Revision(T0.AddMinutes(1)), Probe(T0.AddMinutes(25)) };

        Assert.DoesNotContain(Translate(T0.AddMinutes(60), windows, facts).Events, e => e.Type == DomainEventTypes.RolledOut);
    }

    [Fact]
    public void ADeploymentWithANewRevisionAndAHealthyWindowIsAConfirmedRollout()
    {
        var facts = new[] { ProdDeploy(T0), Revision(T0.AddMinutes(1)) };

        Assert.DoesNotContain(Translate(T0.AddMinutes(10), facts).Events, e => e.Type == DomainEventTypes.RolledOut);

        var rolled = Assert.Single(Translate(T0.AddMinutes(20), facts).Events, e => e.Type == DomainEventTypes.RolledOut);
        Assert.Equal("Work Orders UI 1.0.180 rolled out to Prod", rolled.Title);
        Assert.Equal(RolloutConfidence.Confirmed, rolled.Confidence);
        Assert.Equal(T0 + DomainTranslator.HealthWindow, rolled.OccurredAt);
        Assert.Equal("Deployments-71", rolled.DeploymentId);
        Assert.Equal(2, rolled.EvidenceKeys.Count);
    }

    [Fact]
    public void WithoutARevisionTheRolloutIsPartial()
    {
        var rolled = Assert.Single(Translate(T0.AddHours(1), ProdDeploy(T0)).Events, e => e.Type == DomainEventTypes.RolledOut);
        Assert.Equal(RolloutConfidence.Partial, rolled.Confidence);
        Assert.Contains("no new revision observed", rolled.Outcome, StringComparison.Ordinal);
    }

    [Fact]
    public void FailedProbesAfterADeploymentAreOneUnhealthyEpisodeNamingItAndNoRollout()
    {
        var facts = new[] { ProdDeploy(T0), Probe(T0.AddMinutes(3)), Probe(T0.AddMinutes(4)), Probe(T0.AddMinutes(5)) };

        var during = Translate(T0.AddMinutes(10), facts);
        var unhealthy = Assert.Single(during.Events, e => e.Type == DomainEventTypes.StageUnhealthy);
        Assert.Equal("Work Orders UI in Prod unhealthy after the 1.0.180 deployment", unhealthy.Title);
        Assert.Equal(("Deployments-71", "1.0.180", "prod"), (unhealthy.DeploymentId, unhealthy.Version, unhealthy.Stage));
        Assert.Equal(3, unhealthy.EvidenceKeys.Count);
        Assert.Equal(T0.AddMinutes(3), unhealthy.OccurredAt);
        Assert.DoesNotContain(during.Events, e => e.Type == DomainEventTypes.StageRecovered);
        Assert.Equal(3, during.Dispositions.Count(d => d.DomainEventId == unhealthy.Id));

        var after = Translate(T0.AddMinutes(30), facts);
        var recovered = Assert.Single(after.Events, e => e.Type == DomainEventTypes.StageRecovered);
        Assert.Equal(T0.AddMinutes(5) + DomainTranslator.EpisodeGap, recovered.OccurredAt);
        Assert.Equal("Work Orders UI in Prod recovered", recovered.Title);
        Assert.DoesNotContain(after.Events, e => e.Type == DomainEventTypes.RolledOut);
    }

    [Fact]
    public void ProbesFarApartAreSeparateEpisodesAndAnUnrelatedOneNamesNoDeployment()
    {
        var result = Translate(T0.AddHours(2), Probe(T0), Probe(T0.AddMinutes(1)), Probe(T0.AddMinutes(40)), Probe(T0.AddMinutes(40), stage: "uat"));

        var unhealthy = result.Events.Where(e => e.Type == DomainEventTypes.StageUnhealthy).ToList();
        Assert.Equal(3, unhealthy.Count);
        Assert.All(unhealthy, e => Assert.Null(e.DeploymentId));
        Assert.Equal(3, result.Events.Count(e => e.Type == DomainEventTypes.StageRecovered));
    }

    [Fact]
    public void ProbesExactlyTheGapApartStartANewEpisode()
    {
        var result = Translate(T0.AddHours(1), Probe(T0), Probe(T0.Add(DomainTranslator.EpisodeGap)));
        Assert.Equal(2, result.Events.Count(e => e.Type == DomainEventTypes.StageUnhealthy));
    }

    [Fact]
    public void AnIncidentInAnotherStageDoesNotStopTheRollout()
    {
        var result = Translate(T0.AddHours(1), ProdDeploy(T0), Probe(T0.AddMinutes(5), stage: "uat"));
        Assert.Single(result.Events, e => e.Type == DomainEventTypes.RolledOut);
    }

    [Fact]
    public void WorkItemsOpenAndCloseInTheSystemsLanguageAndEditsAreIgnored()
    {
        var opened = Issue("issues", "opened", 319, T0);
        var comment = Issue("issue_comment", "created", 319, T0.AddMinutes(5));
        var closed = Issue("issues", "closed", 319, T0.AddHours(3));

        var result = Translate(T0.AddHours(4), opened, comment, closed);

        Assert.Equal([DomainEventTypes.WorkItemOpened, DomainEventTypes.WorkItemClosed], result.Events.Select(e => e.Type));
        Assert.Equal("Work Orders UI: work item #319 opened", result.Events[0].Title);
        Assert.Equal(TranslationOutcome.Ignored, result.Dispositions.Single(d => d.IdempotencyKey == comment.IdempotencyKey).Outcome);
    }

    [Fact]
    public void RolloutsAndEpisodesAreDeterministicForTheSameFactsAndClock()
    {
        var facts = new List<ObservedEvent> { ProdDeploy(T0), Revision(T0.AddMinutes(1)), Probe(T0.AddMinutes(40)), ProdDeploy(T0.AddMinutes(50), "1.0.181", "Deployments-72") };
        var first = Translate(T0.AddHours(2), [.. facts]);
        facts.Reverse();
        var second = Translate(T0.AddHours(2), [.. facts, .. facts]);

        Assert.Equal(Snapshot(first), Snapshot(second));
        Assert.Equal(2, first.Events.Count(e => e.Type == DomainEventTypes.RolledOut));
    }

    private static string Snapshot(TranslationResult result)
        => JsonSerializer.Serialize(result.Events.Select(e => new { e.Id, e.Type, e.Title, e.OccurredAt, e.Confidence, e.EvidenceKeys }));

    private static ObservedEvent Issue(string eventName, string action, int number, DateTimeOffset at)
    {
        var iso = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        var url = $"https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-workorders/issues/{number}";
        var json = JsonSerializer.Serialize(new
        {
            action,
            issue = new { number, title = $"Work {number}", updated_at = iso, html_url = url },
            comment = eventName == "issue_comment" ? new { created_at = iso, html_url = url + "#c1" } : null,
            repository = new { name = "cmdemo1-workorders", full_name = "clearmeasure-aisf-sample-apps/cmdemo1-workorders" }
        });
        var e = GitHubEventNormalizer.NormalizeWebhook(eventName, $"d-issue-{eventName}-{action}-{number}", json, at);
        e.Id = Math.Abs(e.IdempotencyKey.GetHashCode(StringComparison.Ordinal)) % 100000 + 1;
        return e;
    }
}
