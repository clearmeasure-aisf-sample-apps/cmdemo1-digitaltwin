using System.Text.Json;
using DigitalTwin.Core.Configuration;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Systems;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DigitalTwin.Application.Configuration;

/// <summary>How the twin follows its config (ADR-061). <see cref="RestartToApply"/>: restart once to start systems a new revision adds.</summary>
public sealed class TwinConfigOptions
{
    public bool RestartToApply { get; init; } = true;
}

/// <summary>What this process added at startup from the stored last good config (ADR-061), and why it could not, if it could not.</summary>
public sealed record TwinConfigStartup(IReadOnlyList<string> Added, string? Problem);

/// <summary>
/// Where the twin's config stands (#77). <see cref="State"/> is <c>in-sync</c>, <c>pending</c> (the last good config adds systems
/// this twin does not run yet), <c>rejected</c> (the latest revision failed validation, so the last good config stays),
/// <c>restarting</c> (to start added systems, ADR-061), <c>unreachable</c> or <c>not-checked</c>. Systems the last good config removed
/// are retired at once (ADR-060).
/// </summary>
public sealed record TwinConfigStatus(
    string State,
    DateTimeOffset? CheckedAt,
    TwinConfigRevision? LastGood,
    IReadOnlyList<TwinConfigSystem> Systems,
    TwinConfigPlan? Plan,
    TwinConfigRevision? Rejected,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> Retired,
    TwinConfigStartup? Startup = null);

/// <summary>
/// The twin config reconciler (#77, ADR-059). Each run reads the latest config revision and validates it with
/// <see cref="TwinConfigValidator"/>. A valid revision becomes the last good config (kept in the store, so it survives restarts)
/// and is compared with the systems this twin runs. An invalid revision is rejected with its problems, and the last good config
/// stays in force.
/// </summary>
public sealed class TwinConfigReconciler(
    ITwinConfigSource source,
    ITwinStore store,
    SystemRegistry registry,
    SystemLifecycle lifecycle,
    TimeProvider clock,
    IHostApplicationLifetime? lifetime = null,
    IOptions<TwinConfigOptions>? options = null,
    TwinConfigStartup? startup = null,
    TwinOverrides? overrides = null) : IDisposable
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
            if (problems.Count == 0 && !TwinConfigReconciliation.ActiveIds(TwinConfigReconciliation.Systems(snapshot)).Contains(registry.Primary.SystemSlug, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add($"The primary system '{registry.Primary.SystemSlug}' cannot be removed from the config or made inactive; it is never retired.");
            }
            if (problems.Count > 0)
            {
                return _status = Status("rejected", now, lastGood, snapshot.Revision, problems);
            }

            var good = new LastGood(snapshot.Revision, TwinConfigReconciliation.Systems(snapshot), TwinConfigReconciliation.PlatformsBySystem(snapshot), lastGood?.RestartedFor);
            var (_, added, problem) = TwinConfigReconciliation.WithAddedSystems(registry, TwinConfigReconciliation.ActiveIds(good.Systems), good.Platforms ?? new Dictionary<string, string>());
            // ADR-061: added systems start on a restart, which reads the stored last good config. Restart once per revision, so a
            // system that still does not start cannot cause a restart loop.
            var restart = added.Count > 0 && lifetime is not null && (options?.Value.RestartToApply ?? true) && good.RestartedFor != good.Revision.Sha;
            if (restart)
            {
                good = good with { RestartedFor = good.Revision.Sha };
            }
            await store.UpsertCursorAsync(new IngestionCursor
            {
                SourceKey = CursorKey,
                LastAttemptAt = now,
                LastSuccessAt = now,
                LastCursor = JsonSerializer.Serialize(good, Json),
                Status = "ok"
            }, ct);
            _status = Status(restart ? "restarting" : null, now, good, null, problem is null ? [] : [problem]);
            if (restart)
            {
                lifetime!.StopApplication();
            }
            return _status;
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
        // ADR-062: the last good config's overrides apply at once, without a restart.
        if (good is not null)
        {
            overrides?.Apply(good.Systems);
        }
        var plan = good is null ? null : TwinConfigReconciliation.Plan(registry.Systems.Select(s => s.SystemSlug), TwinConfigReconciliation.ActiveIds(good.Systems));
        // ADR-060: the last good config's retirements apply at once; ADR-061: systems it adds start with one restart.
        var retired = plan is null ? lifecycle.Retired.Order(StringComparer.OrdinalIgnoreCase).ToList() : lifecycle.Apply(plan.Retired);
        var resolved = state ?? (plan!.Added.Count == 0 ? "in-sync" : "pending");
        return new TwinConfigStatus(resolved, checkedAt, good?.Revision, good?.Systems ?? [], plan, rejected, problems, retired, startup);
    }

    private async Task<LastGood?> LoadLastGoodAsync(CancellationToken ct)
    {
        var cursor = (await store.GetCursorsAsync(ct)).FirstOrDefault(c => c.SourceKey == CursorKey);
        return string.IsNullOrEmpty(cursor?.LastCursor) ? null : JsonSerializer.Deserialize<LastGood>(cursor.LastCursor, Json);
    }

    /// <summary>
    /// At startup (ADR-061): the deployed registry plus the systems the stored last good config adds. Returns the deployed registry
    /// unchanged, with the reason, when nothing is stored or the added systems do not build.
    /// </summary>
    public static (SystemRegistry Registry, IReadOnlyList<string> Added, string? Problem) WithStoredSystems(SystemRegistry deployed, string? storedLastGood)
    {
        if (string.IsNullOrEmpty(storedLastGood))
        {
            return (deployed, [], null);
        }
        LastGood? good;
        try
        {
            good = JsonSerializer.Deserialize<LastGood>(storedLastGood, Json);
        }
        catch (JsonException ex)
        {
            return (deployed, [], $"the stored twin config could not be read: {ex.Message}");
        }
        return good is null
            ? (deployed, [], null)
            : TwinConfigReconciliation.WithAddedSystems(deployed, TwinConfigReconciliation.ActiveIds(good.Systems), good.Platforms ?? new Dictionary<string, string>());
    }

    private sealed record LastGood(
        TwinConfigRevision Revision,
        IReadOnlyList<TwinConfigSystem> Systems,
        IReadOnlyDictionary<string, string>? Platforms = null,
        string? RestartedFor = null);
}
