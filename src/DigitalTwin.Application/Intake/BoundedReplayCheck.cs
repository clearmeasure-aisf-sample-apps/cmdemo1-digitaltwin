using System.Security.Cryptography;
using System.Text;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Projections;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Application.Intake;

/// <summary>Outcome of a bounded replay check (ADR-057).</summary>
public sealed record BoundedReplayReport(
    int RawEvents,
    int Facts,
    string PassA,
    string PassB,
    bool Identical,
    int MissingFromJournal,
    int StateFactsMissingFromJournal,
    IReadOnlyList<string> SampleMissing,
    int Failures,
    IReadOnlyList<string> SampleFailures)
{
    /// <summary>Both passes produced the same facts and every raw event normalized: the determinism guarantee (ADR-057).</summary>
    public bool Passed => Identical && Failures == 0;

    /// <summary>Every primary-system fact other than a state observation is already in the live journal.</summary>
    public bool JournalComplete => MissingFromJournal == 0;
}

/// <summary>
/// ADR-057: the per-release replay check on a bounded window. The newest processed raw events are normalized twice, exactly as
/// the intake and a rebuild do (<see cref="IntakePartitioner"/>), and the two passes must produce identical facts. Whether the
/// primary system's facts are already in the live journal is reported too (state observations apart, since journal
/// compaction may fold them). The full double rebuild stays in uat and on demand.
/// </summary>
public sealed class BoundedReplayCheck(IRawIntakeStore rawStore, IntakePartitioner partitioner, SystemRegistry registry, ITwinStore journal)
{
    public const int DefaultWindow = 2000;
    public const int MaxWindow = 20000;
    private const int SampleSize = 10;

    public async Task<BoundedReplayReport> RunAsync(int window, CancellationToken ct)
    {
        var take = Math.Clamp(window, 1, MaxWindow);
        var raw = (await rawStore.ReadLatestAsync(take, ct)).Where(r => r.ProcessedAt is not null && r.DeadLetteredAt is null).ToList();
        var first = Normalize(raw);
        var second = Normalize(raw);
        var primary = first.Facts.Where(f => string.Equals(f.SystemId, registry.Primary.SystemSlug, StringComparison.OrdinalIgnoreCase)).ToList();
        var found = await journal.FindExistingIdempotencyKeysAsync(primary.Select(f => f.Event.IdempotencyKey).ToList(), ct);
        var missing = primary.Where(f => !found.Contains(f.Event.IdempotencyKey)).ToList();
        var stateMissing = missing.Count(f => StateObservations.IsStateEvent(f.Event));
        var factMissing = missing.Where(f => !StateObservations.IsStateEvent(f.Event)).ToList();
        var passA = Fingerprint(first.Facts);
        var passB = Fingerprint(second.Facts);
        return new BoundedReplayReport(
            raw.Count,
            first.Facts.Count,
            passA,
            passB,
            passA == passB && first.Failures.Count == second.Failures.Count,
            factMissing.Count,
            stateMissing,
            [.. factMissing.Take(SampleSize).Select(f => $"{f.Event.EventType} {f.Event.IdempotencyKey}")],
            first.Failures.Count,
            [.. first.Failures.Take(SampleSize)]);
    }

    private (List<(string SystemId, ObservedEvent Event)> Facts, List<string> Failures) Normalize(List<RawIntakeEvent> raw)
    {
        var facts = new List<(string, ObservedEvent)>();
        var failures = new List<string>();
        foreach (var record in raw)
        {
            try
            {
                facts.AddRange(partitioner.Normalize(record).SelectMany(s => s.Events.Select(e => (s.SystemId, e))));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add($"{record.Id}: {ex.GetType().Name}");
            }
        }
        return (facts, failures);
    }

    /// <summary>"count:hash" over every fact's identity and content, in a stable order.</summary>
    public static string Fingerprint(IReadOnlyCollection<(string SystemId, ObservedEvent Event)> facts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var line in facts.Select(Line).Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(line));
            hash.AppendData("\n"u8);
        }
        return $"{facts.Count}:{Convert.ToHexStringLower(hash.GetHashAndReset())[..16]}";
    }

    private static string Line((string SystemId, ObservedEvent Event) fact)
    {
        var e = fact.Event;
        return string.Join('|', fact.SystemId, e.IdempotencyKey, e.EventId, e.EventType, e.SubjectType, e.SubjectId, e.Predicate,
            e.OccurredAt.UtcTicks, e.StageName, e.PipelineId, e.DeployableName, e.Outcome, e.PayloadJson);
    }
}
