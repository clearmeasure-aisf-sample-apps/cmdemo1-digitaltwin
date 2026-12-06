using System.Text.Json;
using DigitalTwin.Core.Configuration;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Systems;

namespace DigitalTwin.Application.Configuration;

/// <summary>
/// Where the twin's config stands (#77). <see cref="State"/> is <c>in-sync</c>, <c>pending</c> (the last good config adds systems
/// this twin does not run yet), <c>rejected</c> (the latest revision failed validation, so the last good config stays),
/// <c>unreachable</c> or <c>not-checked</c>. Systems the last good config removed are retired at once (ADR-059).
/// </summary>
public sealed record TwinConfigStatus(
    string State,
    DateTimeOffset? CheckedAt,
    TwinConfigRevision? LastGood,
    IReadOnlyList<TwinConfigSystem> Systems,
    TwinConfigPlan? Plan,
    TwinConfigRevision? Rejected,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> Retired);

/// <summary>
/// The twin config reconciler (#77, ADR-058). Each run reads the latest config revision and validates it with
/// <see cref="TwinConfigValidator"/>. A valid revision becomes the last good config (kept in the store, so it survives restarts)
/// and is compared with the systems this twin runs. An invalid revision is rejected with its problems, and the last good config
/// stays in force.
/// </summary>
public sealed class TwinConfigReconciler(ITwinConfigSource source, ITwinStore store, SystemRegistry registry, SystemLifecycle lifecycle, TimeProvider clock) : IDisposable
{
    private const string CursorKey = "twin-config";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TwinConfigStatus? _status;

    public async Task<TwinConfigStatus> RunAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var lastGood = await LoadLastGoodAsync(ct);
            var now = clock.GetUtcNow();
            var snapshot = await source.ReadAsync(ct);
            if (snapshot is null)
            {
                return _status = Status("unreachable", now, lastGood, null, []);
            }

            var problems = TwinConfigValidator.Validate(snapshot.Files, path => snapshot.Platforms.GetValueOrDefault(path)).ToList();
            if (problems.Count == 0 && !TwinConfigReconciliation.Systems(snapshot).Any(s => string.Equals(s.SystemId, registry.Primary.SystemSlug, StringComparison.OrdinalIgnoreCase)))
            {
                problems.Add($"The primary system '{registry.Primary.SystemSlug}' cannot be removed from the config; it is never retired.");
            }
            if (problems.Count > 0)
            {
                return _status = Status("rejected", now, lastGood, snapshot.Revision, problems);
            }

            var good = new LastGood(snapshot.Revision, TwinConfigReconciliation.Systems(snapshot));
            await store.UpsertCursorAsync(new IngestionCursor
            {
                SourceKey = CursorKey,
                LastAttemptAt = now,
                LastSuccessAt = now,
                LastCursor = JsonSerializer.Serialize(good, Json),
                Status = "ok"
            }, ct);
            return _status = Status(null, now, good, null, []);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    /// <summary>The latest run's result, or the stored last good config before the first run.</summary>
    public async Task<TwinConfigStatus> GetStatusAsync(CancellationToken ct)
        => _status ?? Status("not-checked", null, await LoadLastGoodAsync(ct), null, []);

    /// <summary>At startup: applies the stored last good config (its retirements) before the first read from GitHub.</summary>
    public async Task<TwinConfigStatus> ApplyStoredAsync(CancellationToken ct)
    {
        var status = await GetStatusAsync(ct);
        _status ??= status;
        return status;
    }

    private TwinConfigStatus Status(string? state, DateTimeOffset? checkedAt, LastGood? good, TwinConfigRevision? rejected, IReadOnlyList<string> problems)
    {
        var plan = good is null ? null : TwinConfigReconciliation.Plan(registry.Systems.Select(s => s.SystemSlug), good.Systems.Select(s => s.SystemId));
        // ADR-059: the last good config's retirements apply at once; systems it adds start at the next deploy.
        var retired = plan is null ? lifecycle.Retired.Order(StringComparer.OrdinalIgnoreCase).ToList() : lifecycle.Apply(plan.Retired);
        var resolved = state ?? (plan!.Added.Count == 0 ? "in-sync" : "pending");
        return new TwinConfigStatus(resolved, checkedAt, good?.Revision, good?.Systems ?? [], plan, rejected, problems, retired);
    }

    private async Task<LastGood?> LoadLastGoodAsync(CancellationToken ct)
    {
        var cursor = (await store.GetCursorsAsync(ct)).FirstOrDefault(c => c.SourceKey == CursorKey);
        return string.IsNullOrEmpty(cursor?.LastCursor) ? null : JsonSerializer.Deserialize<LastGood>(cursor.LastCursor, Json);
    }

    private sealed record LastGood(TwinConfigRevision Revision, IReadOnlyList<TwinConfigSystem> Systems);
}
