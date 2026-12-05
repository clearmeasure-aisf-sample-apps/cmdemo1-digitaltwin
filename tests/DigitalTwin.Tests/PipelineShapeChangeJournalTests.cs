using System.Text.Json;
using DigitalTwin.Application.Pipelines;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Systems;
using DigitalTwin.Core.Translation;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>#80 slice 2: a real pipeline shape change is journaled once and becomes a PipelineShapeChanged domain event.</summary>
public sealed class PipelineShapeChangeJournalTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-05T06:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    private sealed class RecordingSink : IPipelineShapeChangeSink
    {
        public bool Fails { get; init; }

        public List<(string SystemId, PipelineShapeChange Change)> Published { get; } = [];

        public Task PublishAsync(string systemId, PipelineShapeChange change, CancellationToken ct)
        {
            if (Fails)
            {
                throw new InvalidOperationException("journal unavailable");
            }
            Published.Add((systemId, change));
            return Task.CompletedTask;
        }
    }

    private static PipelineShapeService Service(ManualClock clock, IPipelineShapeChangeSink sink, params IPipelineShapeSource[] sources)
        => new(sources, new SystemRegistry([PlatformDefinition.Cmdemo1()]), new PipelineBaselineCatalog([]), clock,
            NullLogger<PipelineShapeService>.Instance, sink);

    [Fact]
    public async Task OnlyARealChangeIsJournaledAndOnlyOnce()
    {
        var clock = new ManualClock(T0);
        var sink = new RecordingSink();
        var octopus = PipelineShapeServiceTests.Octopus();
        using var service = Service(clock, sink, PipelineShapeServiceTests.GitHub(), octopus);

        await service.DiscoverAsync(null, CancellationToken.None);
        clock.Now = T0.AddHours(6);
        await service.DiscoverAsync(null, CancellationToken.None);
        Assert.Empty(sink.Published);

        octopus.Next = () => PipelineFixtures.Octopus(PipelineFixtures.ProcessWithoutSignOff());
        clock.Now = T0.AddHours(12);
        await service.DiscoverAsync(null, CancellationToken.None);
        clock.Now = T0.AddHours(18);
        await service.DiscoverAsync(null, CancellationToken.None);

        var (systemId, change) = Assert.Single(sink.Published);
        Assert.Equal("cmdemo1", systemId);
        Assert.Equal(T0.AddHours(12), change.At);
        Assert.Equal(service.Get("cmdemo1")!.Current!.Fingerprint, change.AfterFingerprint);
        Assert.NotEmpty(change.Diff);
    }

    [Fact]
    public async Task AJournalFailureKeepsTheChangeInHistoryAndDiscoveryGoesOn()
    {
        var clock = new ManualClock(T0);
        var octopus = PipelineShapeServiceTests.Octopus();
        using var service = Service(clock, new RecordingSink { Fails = true }, PipelineShapeServiceTests.GitHub(), octopus);
        await service.DiscoverAsync(null, CancellationToken.None);

        octopus.Next = () => PipelineFixtures.Octopus(PipelineFixtures.ProcessWithoutSignOff());
        clock.Now = T0.AddHours(6);
        await service.DiscoverAsync(null, CancellationToken.None);

        Assert.Single(service.Get("cmdemo1")!.History);
        Assert.Equal(T0.AddHours(6), service.LastDiscoveryAt);
    }

    [Fact]
    public void TheFactIsKeyedByTheFingerprintsAndCapsItsDifferences()
    {
        var differences = Enumerable.Range(0, 60)
            .Select(i => new PipelineDriftFinding(PipelineDriftKinds.DeploymentStepAdded, $"step {i}", $"Step {i} added", PipelineDriftSeverity.Info))
            .ToList();

        var fact = PipelineShapeChangedFact.Create("cmdemo1", "aaa", "bbb", differences, T0);
        var again = PipelineShapeChangedFact.Create("cmdemo1", "aaa", "bbb", differences, T0.AddHours(1));

        Assert.Equal("pipeline-shape:cmdemo1:aaa->bbb", fact.IdempotencyKey);
        Assert.Equal(fact.IdempotencyKey, again.IdempotencyKey);
        Assert.Equal((EventSourceKind.Twin, PipelineShapeChangedFact.EventType, "cmdemo1"), (fact.Source, fact.EventType, fact.SubjectId));
        Assert.Equal("Pipeline shape changed: 60 differences", fact.Summary);
        using var payload = JsonDocument.Parse(fact.PayloadJson);
        Assert.Equal(60, payload.RootElement.GetProperty("differenceCount").GetInt32());
        Assert.Equal(PipelineShapeChangedFact.MaxDifferences, payload.RootElement.GetProperty("differences").GetArrayLength());
    }

    [Fact]
    public void TheFactRoutesToItsSystemAndAnUnknownSystemIsNotClaimed()
    {
        var router = new SystemRouter(new SystemRegistry([PlatformDefinition.Cmdemo1()]));
        var known = PipelineShapeChangedFact.Create("CMDEMO1", "a", "b", [], T0);
        var unknown = PipelineShapeChangedFact.Create("contoso", "a", "b", [], T0);

        var route = router.Route(known);
        Assert.Equal((FactScope.System, "cmdemo1"), (route.Scope, route.SystemId));
        Assert.NotEqual(FactScope.System, router.Route(unknown).Scope);
    }

    [Fact]
    public void TheFactBecomesAPipelineShapeChangedEventWithItsEvidence()
    {
        var registry = new SystemRegistry([PlatformDefinition.Cmdemo1()]);
        var fact = PipelineShapeChangedFact.Create("cmdemo1", "aaa", "bbb",
            [new PipelineDriftFinding(PipelineDriftKinds.SignOffRemoved, "prod", "Sign-off removed before prod", PipelineDriftSeverity.High)], T0);

        var result = DomainTranslator.Translate([new TranslationInput(fact, new SystemRouter(registry).Route(fact), FactKeys.None)], registry);

        var ev = Assert.Single(result.Events);
        Assert.Equal(DomainEventTypes.PipelineShapeChanged, ev.Type);
        Assert.Equal("cmdemo1: Pipeline shape changed: 1 difference", ev.Title);
        Assert.Equal(T0, ev.OccurredAt);
        Assert.Equal([fact.IdempotencyKey], ev.EvidenceKeys);
        Assert.Contains(TranslationRules.All, r => r is { Match: PipelineShapeChangedFact.EventType, Action: RuleAction.Translate });
    }
}
