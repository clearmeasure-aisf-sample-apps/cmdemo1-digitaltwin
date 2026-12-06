namespace DigitalTwin.Core.Connectors;

/// <summary>
/// While a history backfill runs (ADR-066), how far back a source's full backfill reads: Octopus pages its deployments, releases,
/// tasks, interruptions and audit events back to <see cref="Since"/> instead of reading the newest page. Null otherwise.
/// </summary>
public sealed class HistoryBackfillWindow
{
    private readonly Lock _lock = new();
    private DateTimeOffset? _since;

    public DateTimeOffset? Since
    {
        get { lock (_lock) { return _since; } }
    }

    /// <summary>Opens the window until the returned scope is disposed.</summary>
    public IDisposable Open(DateTimeOffset since)
    {
        lock (_lock)
        {
            _since = since;
        }
        return new Closer(this);
    }

    private sealed class Closer(HistoryBackfillWindow owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._lock)
            {
                owner._since = null;
            }
        }
    }
}
