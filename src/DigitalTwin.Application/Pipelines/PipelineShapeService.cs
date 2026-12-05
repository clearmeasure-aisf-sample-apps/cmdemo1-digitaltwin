using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Hierarchy;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Systems;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DigitalTwin.Application.Pipelines;

/// <summary>Approved baselines from configuration (the committed copy). A system without one gets its first discovery as a provisional baseline.</summary>
public sealed class PipelineBaselineCatalog(IEnumerable<PipelineBaseline> baselines)
{
    private readonly Dictionary<string, PipelineBaseline> _bySystem = baselines.ToDictionary(b => b.SystemId, StringComparer.OrdinalIgnoreCase);

    public PipelineBaseline? Find(string systemId) => _bySystem.GetValueOrDefault(systemId);
}

/// <summary>A change between two consecutive discoveries of one system's shape.</summary>
public sealed record PipelineShapeChange(DateTimeOffset At, string BeforeFingerprint, string AfterFingerprint, IReadOnlyList<PipelineDriftFinding> Diff);

public sealed record PipelineBaselineView(string Source, string ApprovedBy, DateTimeOffset? ApprovedAt, string Fingerprint);

public sealed record PipelineShapeView(
    string SystemId,
    PipelineShape? Current,
    PipelineBaselineView? Baseline,
    IReadOnlyList<PipelineDriftFinding> Drift,
    IReadOnlyList<PipelineShapeChange> History,
    IReadOnlyList<string> Notes,
    DateTimeOffset? LastAttemptAt);

public sealed record PipelineShapeSummary(string SystemId, string? Fingerprint, DateTimeOffset? DiscoveredAt, IReadOnlyList<string> Environments, int Builds, int Projects, int DriftCount, int HighDriftCount, string? BaselineSource);

/// <summary>
/// Discovers each system's pipeline shape from its sources, caches it, keeps the last shape changes and compares it with the
/// approved baseline (#80). Each real change is also journaled through <see cref="IPipelineShapeChangeSink"/> (one small row
/// per change, so the database size stays flat). Queries never call vendors.
/// </summary>
public sealed partial class PipelineShapeService(
    IEnumerable<IPipelineShapeSource> sources,
    SystemRegistry registry,
    PipelineBaselineCatalog baselines,
    TimeProvider clock,
    ILogger<PipelineShapeService> logger,
    IPipelineShapeChangeSink? changes = null) : IDisposable
{
    public const int HistoryLimit = 20;
    public const string ConfiguredBaseline = "configured";
    public const string FirstDiscoveryBaseline = "first discovery (provisional)";

    private readonly IReadOnlyList<IPipelineShapeSource> _sources = sources.ToList();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, SystemState> _state = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _read = new();

    [LoggerMessage(Level = LogLevel.Information, Message = "Pipeline shape of {SystemId} changed: {Before} -> {After} ({Count} differences)")]
    private partial void LogShapeChanged(string systemId, string before, string after, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pipeline shape change of {SystemId} was not journaled")]
    private partial void LogShapeChangeNotJournaled(Exception ex, string systemId);

    public DateTimeOffset? LastDiscoveryAt { get; private set; }

    /// <summary>When discovery last ran, whether or not it succeeded; the scheduler backs off from this.</summary>
    public DateTimeOffset? LastDiscoveryAttemptAt { get; private set; }

    /// <summary>Discovers every system (or one). Discoveries never overlap.</summary>
    public async Task DiscoverAsync(string? systemId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var system in registry.Systems.Where(s => systemId is null || s.SystemSlug.Equals(systemId, StringComparison.OrdinalIgnoreCase)))
            {
                await DiscoverSystemAsync(system, ct);
            }
            LastDiscoveryAt = clock.GetUtcNow();
        }
        finally
        {
            LastDiscoveryAttemptAt = clock.GetUtcNow();
            _gate.Release();
        }
    }

    /// <summary>Infrastructure per environment (#80 slice 3); an incomplete Azure read keeps what it found last time.</summary>
    private static IEnumerable<EnvironmentResources> InfrastructureOf(List<PipelineShapeFragment> fragments, PipelineShape? previous)
        => fragments.Any(f => f is { Complete: false, Source: "azure" }) && previous is not null
            ? previous.Infrastructure
            : fragments.SelectMany(f => f.Resources);

    private async Task DiscoverSystemAsync(PlatformDefinition system, CancellationToken ct)
    {
        var fragments = new List<PipelineShapeFragment>();
        foreach (var source in _sources)
        {
            try
            {
                fragments.Add(await source.DiscoverAsync(system, ct));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                fragments.Add(PipelineShapeFragment.Unavailable(source.Name, $"{source.Name} failed: {ex.Message}"));
            }
        }

        var now = clock.GetUtcNow();
        SystemState? state;
        lock (_read)
        {
            state = _state.GetValueOrDefault(system.SystemSlug);
        }
        var previous = state?.Current;
        // An incomplete source keeps what it found last time instead of making its part look removed.
        var builds = fragments.Any(f => !f.Complete && f.Source == "github") && previous is not null
            ? previous.Builds
            : fragments.SelectMany(f => f.Builds);
        var projects = fragments.Any(f => !f.Complete && f.Source == "octopus") && previous is not null
            ? previous.Projects
            : fragments.SelectMany(f => f.Projects);
        // Environments come from Octopus: an incomplete Octopus read keeps them together with the projects above.
        var environments = fragments.Any(f => f is { Complete: false, Source: "octopus" }) && previous is not null
            ? [.. previous.Environments]
            : fragments.SelectMany(f => f.Environments).ToList();
        if (environments.Count == 0 && previous is not null)
        {
            environments = [.. previous.Environments];
        }
        var shape = PipelineShape.Create(system.SystemSlug, now, builds, projects, environments, InfrastructureOf(fragments, previous));
        var notes = fragments.SelectMany(f => f.Notes.Select(n => $"{f.Source}: {n}")).ToList();
        PipelineShapeChange? changed = null;

        lock (_read)
        {
            var next = state ?? new SystemState();
            if (previous is not null && previous.Fingerprint != shape.Fingerprint)
            {
                var diff = PipelineShapeComparer.Compare(previous, shape);
                changed = new PipelineShapeChange(now, previous.Fingerprint, shape.Fingerprint, diff);
                next.History.Insert(0, changed);
                if (next.History.Count > HistoryLimit)
                {
                    next.History.RemoveRange(HistoryLimit, next.History.Count - HistoryLimit);
                }
                LogShapeChanged(system.SystemSlug, previous.Fingerprint, shape.Fingerprint, diff.Count);
            }
            next.Current = previous is not null && previous.Fingerprint == shape.Fingerprint ? previous : shape;
            if (fragments.All(f => f.Complete))
            {
                next.Provisional ??= next.Current;
            }
            next.Notes = notes;
            next.LastAttemptAt = now;
            _state[system.SystemSlug] = next;
        }
        await JournalAsync(system.SystemSlug, changed, ct);
    }

    private async Task JournalAsync(string systemId, PipelineShapeChange? change, CancellationToken ct)
    {
        if (change is null || changes is null)
        {
            return;
        }
        try
        {
            await changes.PublishAsync(systemId, change, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The in-memory history still has it; the next real change is journaled as usual.
            LogShapeChangeNotJournaled(ex, systemId);
        }
    }

    public void Dispose() => _gate.Dispose();

    public IReadOnlyList<PipelineShapeSummary> List()
        => [.. registry.Systems.Select(s =>
        {
            var view = Get(s.SystemSlug)!;
            return new PipelineShapeSummary(s.SystemSlug, view.Current?.Fingerprint, view.Current?.DiscoveredAt, view.Current?.Environments ?? [],
                view.Current?.Builds.Count ?? 0, view.Current?.Projects.Count ?? 0, view.Drift.Count,
                view.Drift.Count(d => d.Severity == PipelineDriftSeverity.High), view.Baseline?.Source);
        })];

    public PipelineShapeView? Get(string systemId)
    {
        var system = registry.Find(systemId);
        if (system is null)
        {
            return null;
        }
        SystemState? state;
        lock (_read)
        {
            state = _state.GetValueOrDefault(system.SystemSlug);
        }
        var (baseline, source) = BaselineFor(system.SystemSlug, state);
        var drift = baseline is not null && state?.Current is not null ? PipelineShapeComparer.Compare(baseline.Shape, state.Current) : [];
        return new PipelineShapeView(
            system.SystemSlug,
            state?.Current,
            baseline is null ? null : new PipelineBaselineView(source!, baseline.ApprovedBy, baseline.ApprovedAt, baseline.Shape.Fingerprint),
            drift,
            [.. state?.History ?? []],
            [.. state?.Notes ?? []],
            state?.LastAttemptAt);
    }

    /// <summary>The current shape as baseline JSON to commit; committing it (by pull request) is the approval.</summary>
    public PipelineBaseline? BaselineCandidate(string systemId)
    {
        var view = Get(systemId);
        return view?.Current is null ? null : new PipelineBaseline(view.SystemId, "", null, view.Current);
    }

    private (PipelineBaseline? Baseline, string? Source) BaselineFor(string systemId, SystemState? state)
        => baselines.Find(systemId) is { } configured
            ? (configured, ConfiguredBaseline)
            : state?.Provisional is { } first
                ? (new PipelineBaseline(systemId, "first discovery", first.DiscoveredAt, first), FirstDiscoveryBaseline)
                : (null, null);

    private sealed class SystemState
    {
        public PipelineShape? Current { get; set; }
        public PipelineShape? Provisional { get; set; }
        public List<PipelineShapeChange> History { get; } = [];
        public List<string> Notes { get; set; } = [];
        public DateTimeOffset? LastAttemptAt { get; set; }
    }
}

/// <summary>
/// Runs discovery after start-up, every <see cref="Interval"/>, and soon after any connector signals a possible shape change.
/// </summary>
public sealed partial class PipelineShapeDiscoveryService(
    PipelineShapeService shapes,
    Connectors.ConnectorHost connectors,
    Microsoft.Extensions.Options.IOptions<Services.PollingOptions> pollingOptions,
    TimeProvider clock,
    ILogger<PipelineShapeDiscoveryService> logger) : BackgroundService
{
    public static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan SignalCheck = TimeSpan.FromMinutes(5);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Pipeline shape discovery failed")]
    private partial void LogFailed(Exception ex);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!pollingOptions.Value.EnableBackgroundWorkers)
        {
            return;
        }
        try
        {
            await Task.Delay(StartupDelay, clock, stoppingToken);
            using var timer = new PeriodicTimer(SignalCheck, clock);
            do
            {
                // Back off from the last attempt, so a discovery that keeps failing retries every 6 hours, not every 5 minutes.
                var last = shapes.LastDiscoveryAttemptAt;
                var signalled = connectors.GetHealth().Any(h => h.LastShapeSignalAt is { } at && (last is null || at > last));
                if (last is null || signalled || clock.GetUtcNow() - last >= Interval)
                {
                    try
                    {
                        await shapes.DiscoverAsync(null, stoppingToken);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        LogFailed(ex);
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
