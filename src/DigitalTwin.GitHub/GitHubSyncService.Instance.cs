using System.Globalization;
using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Observation;

namespace DigitalTwin.GitHub;

/// <summary>
/// An extra GitHub instance (#78 slice 5) polls only its own system's repositories with its own token, and journals pull request,
/// release and workflow run facts with keys scoped by the instance. It writes no read models (keyed by repository name without a
/// system key, held at the database quota), syncs no GitOps desired state or board, and registers no webhooks.
/// </summary>
public sealed partial class GitHubSyncService
{
    public async Task SyncInstanceAsync(GitHubInstanceScope scope, bool fullBackfill, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var now = timeProvider.GetUtcNow();
        var cursor = new IngestionCursor { SourceKey = scope.InstanceId, LastAttemptAt = now, Status = "running" };
        try
        {
            EnsureInstanceToken(scope);
            var facts = await CollectInstanceFactsAsync(fullBackfill, now, ct);
            cursor.ItemsProcessed = await intake.PublishAsync(ConnectorFactScope.Apply(facts, scope.InstanceId), EventSourceKind.GitHub,
                fullBackfill ? IngestionChannel.Backfill : IngestionChannel.Poll, ct);
            cursor.Status = gh.IsRestPaused(out _) ? "rate-limit-paused" : "ok";
            cursor.LastSuccessAt = timeProvider.GetUtcNow();
            cursor.LastCursor = now.ToString("O", CultureInfo.InvariantCulture);
            await store.UpsertCursorAsync(cursor, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogGitHubSyncFailed(ex);
            cursor.Status = "error";
            cursor.LastError = ex.Message;
            await store.UpsertCursorAsync(cursor, ct);
            throw;
        }
    }

    private void EnsureInstanceToken(GitHubInstanceScope scope)
    {
        if (string.IsNullOrWhiteSpace(options.Value.Token))
        {
            throw new InvalidOperationException($"{scope.InstanceId}: its credential secret is not configured.");
        }
    }

    private async Task<List<ObservedEvent>> CollectInstanceFactsAsync(bool fullBackfill, DateTimeOffset now, CancellationToken ct)
    {
        var repos = fullBackfill ? platform.GitHub.ObservedRepositories : platform.GitHub.PolledRepositories;
        var facts = new List<ObservedEvent>();
        await FetchBatchRepositoriesGraphQlAsync(repos, fullBackfill, now, [], [], [], facts, ct);
        foreach (var repo in repos)
        {
            if (gh.IsRestPaused(out _))
            {
                break;
            }
            await SyncWorkflowRunsForRepoAsync(repo, fullBackfill, now, [], facts, ct);
        }
        return facts;
    }
}

/// <summary>An extra GitHub instance as an <see cref="Core.Ports.IGitHubSyncService"/>: polls its repositories, nothing else (#78 slice 5).</summary>
public sealed class GitHubInstanceSync(GitHubSyncService inner, GitHubInstanceScope scope) : Core.Ports.IGitHubSyncService
{
    public Task SyncAsync(bool fullBackfill, CancellationToken ct) => inner.SyncInstanceAsync(scope, fullBackfill, ct);

    public Task SyncBoardOnlyAsync(CancellationToken ct) => Task.CompletedTask;

    public Task SyncRepositoryAsync(string repositoryName, CancellationToken ct) => inner.SyncInstanceAsync(scope, fullBackfill: false, ct);

    public Task<IReadOnlyList<WebhookRegistrationStatus>> EnsureWebhooksRegisteredAsync(string twinPublicBaseUrl, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<WebhookRegistrationStatus>>([]);
}
