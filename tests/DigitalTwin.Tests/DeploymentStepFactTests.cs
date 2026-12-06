using DigitalTwin.Core.Connectors;
using DigitalTwin.Core.Hierarchy;
using System.Net;
using System.Text;
using System.Text.Json;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Normalization;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Pipelines;
using DigitalTwin.Core.Ports;
using DigitalTwin.Core.Projections;
using DigitalTwin.Core.Translation;
using DigitalTwin.Octopus;
using DigitalTwin.Persistence;
using DigitalTwin.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DigitalTwin.Tests;

/// <summary>Recorded (secret-free, log text stripped) Octopus task details for cmdemo1, captured 2026-11-29.</summary>
internal static class TaskDetailsFixtures
{
    public static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-11-30T02:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    public static string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "octopus", name));

    public static readonly OctopusDeploymentContext UiProd = new("ServerTasks-12391811", "Deployments-60604", "Releases-1", "cmdemo1-ui", "prod", "2.4.2909", "https://clearmeasure.octopus.app", "Spaces-355");
    public static readonly OctopusDeploymentContext TwinProd = new("ServerTasks-12391845", "Deployments-60609", "Releases-2", "cmdemo1-digitaltwin", "prod", "1.0.151", "https://clearmeasure.octopus.app", "Spaces-355");

    public static IReadOnlyList<ObservedEvent> UiProdSteps() => OctopusTaskDetailsParser.Parse(Read("details-ui-prod-success.json"), UiProd, IngestionChannel.Poll, At);

    public static IReadOnlyList<ObservedEvent> TwinProdSteps() => OctopusTaskDetailsParser.Parse(Read("details-twin-prod-failed.json"), TwinProd, IngestionChannel.Poll, At);

    /// <summary>The fixture with one step's status replaced.</summary>
    /// <param name="fixture">A fixture file name, or JSON text when <paramref name="raw"/> is true.</param>
    /// <param name="stepName">The step whose name ends with this text.</param>
    /// <param name="status">The Octopus status to set.</param>
    /// <param name="raw">The fixture is already JSON text, not a fixture file name.</param>
    public static string WithStatus(string fixture, string stepName, string status, bool raw = false)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(raw ? fixture : Read(fixture))!;
        foreach (var root in node["ActivityLogs"]!.AsArray())
        {
            foreach (var child in root!["Children"]?.AsArray() ?? [])
            {
                if (child!["Name"]!.GetValue<string>().EndsWith(stepName, StringComparison.Ordinal))
                {
                    child["Status"] = status;
                }
            }
        }
        return node.ToJsonString();
    }
}

public sealed class OctopusTaskDetailsParserTests
{
    [Fact]
    public void ASuccessfulDeploymentListsEachStepWithOutcomeAndDuration()
    {
        var steps = TaskDetailsFixtures.UiProdSteps();

        Assert.Equal(
            ["Sign-off", "Acquire packages", "Record restore point", "Pin version", "Migrate database", "Seed demo employees", "Record database schema",
             "Update deployable", "Verify deployable", "Revert deployable", "Verify revert", "Revert pin"],
            steps.Select(Name));
        Assert.All(steps.Take(9), s => Assert.Equal(EventOutcome.Success, s.Outcome));
        Assert.All(steps.Skip(9), s => Assert.Equal(EventOutcome.Skipped, s.Outcome));
        var migrate = steps.Single(s => Name(s) == "Migrate database");
        using var payload = JsonDocument.Parse(migrate.PayloadJson);
        Assert.Equal(77.5, payload.RootElement.GetProperty("durationSeconds").GetDouble(), 1);
        Assert.Equal(4, payload.RootElement.GetProperty("stepNumber").GetInt32());
        Assert.Equal(5, payload.RootElement.GetProperty("ordinal").GetInt32());
        Assert.Equal(OctopusTaskDetailsParser.StepFinishedType, migrate.EventType);
        Assert.Equal(("Deployments-60604", "Deployments-60604", "Releases-1", "prod"), (migrate.SubjectId, migrate.CorrelationId, migrate.ChainId, migrate.StageName));
        Assert.Equal("Step 'Migrate database' passed in Deploy cmdemo1-ui release 2.4.2909 to prod", migrate.Summary);
        Assert.StartsWith("octopus:step:ServerTasks-12391811:", migrate.IdempotencyKey, StringComparison.Ordinal);
        Assert.Equal("https://clearmeasure.octopus.app/app#/Spaces-355/tasks/ServerTasks-12391811", migrate.SourceUrl);
    }

    [Fact]
    public void AFailedDeploymentNamesTheFailingStepAndSkipsTheRest()
    {
        var steps = TaskDetailsFixtures.TwinProdSteps();

        Assert.Equal(
            ["Acquire packages:Success", "Deploy twin:Failure", "Register hooks and subscriptions:Skipped", "Verify twin:Skipped"],
            steps.Select(s => $"{Name(s)}:{s.Outcome}"));
    }

    [Fact]
    public void WarningsCancellationsAndUnknownStatusesAreMapped()
    {
        var json = TaskDetailsFixtures.WithStatus("details-ui-prod-success.json", "Pin version", "SuccessWithWarning");
        var steps = OctopusTaskDetailsParser.Parse(json, TaskDetailsFixtures.UiProd, IngestionChannel.Poll, TaskDetailsFixtures.At);
        var pin = steps.Single(s => Name(s) == "Pin version");
        Assert.Equal(EventOutcome.Success, pin.Outcome);
        using (var payload = JsonDocument.Parse(pin.PayloadJson))
        {
            Assert.True(payload.RootElement.GetProperty("warning").GetBoolean());
        }

        Assert.Equal(EventOutcome.Canceled, OctopusTaskDetailsParser.Outcome("Canceled"));
        Assert.Null(OctopusTaskDetailsParser.Outcome("Weird"));
        Assert.Null(OctopusTaskDetailsParser.Outcome("Running"));

        var running = TaskDetailsFixtures.WithStatus("details-ui-prod-success.json", "Verify deployable", "Running");
        Assert.DoesNotContain(OctopusTaskDetailsParser.Parse(running, TaskDetailsFixtures.UiProd, IngestionChannel.Poll, TaskDetailsFixtures.At), s => Name(s) == "Verify deployable");
    }

    [Fact]
    public void ParsingTwiceGivesTheSameKeysAndPayloads()
    {
        var first = TaskDetailsFixtures.UiProdSteps();
        var second = OctopusTaskDetailsParser.Parse(TaskDetailsFixtures.Read("details-ui-prod-success.json"), TaskDetailsFixtures.UiProd, IngestionChannel.Webhook, TaskDetailsFixtures.At.AddHours(1));

        Assert.Equal(first.Select(s => s.IdempotencyKey), second.Select(s => s.IdempotencyKey));
        Assert.Equal(first.Select(s => s.PayloadJson), second.Select(s => s.PayloadJson));
        Assert.Equal(first.Count, first.Select(s => s.IdempotencyKey).Distinct().Count());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("""{"Task":{}}""")]
    [InlineData("""{"ActivityLogs":[{"Name":"Apply compliance policies","Children":[]}]}""")]
    [InlineData("""{"ActivityLogs":[{"Name":"Deploy x release 1 to tdd"}]}""")]
    public void MalformedDetailsGiveNoFacts(string json)
        => Assert.Empty(OctopusTaskDetailsParser.Parse(json, TaskDetailsFixtures.UiProd, IngestionChannel.Poll, TaskDetailsFixtures.At));

    [Fact]
    public void NoLogTextIsKept()
    {
        var json = TaskDetailsFixtures.Read("details-ui-prod-success.json").Replace("\"LogElements\": []", "\"LogElements\": [{\"MessageText\":\"super-secret-value\"}]", StringComparison.Ordinal);
        Assert.Contains("super-secret-value", json, StringComparison.Ordinal);

        var steps = OctopusTaskDetailsParser.Parse(json, TaskDetailsFixtures.UiProd, IngestionChannel.Poll, TaskDetailsFixtures.At);

        Assert.NotEmpty(steps);
        Assert.All(steps, s => Assert.DoesNotContain("super-secret-value", s.PayloadJson + s.Summary, StringComparison.Ordinal));
    }

    [Fact]
    public void StepKeysAreReadForTranslation()
    {
        var keys = ObservedFactKeys.Extract(TaskDetailsFixtures.UiProdSteps().Single(s => Name(s) == "Migrate database"));

        Assert.Equal("Migrate database", keys.StepName);
        Assert.Equal(77.5, (keys.StepCompletedAt!.Value - keys.StepStartedAt!.Value).TotalSeconds, 1);
    }

    [Theory]
    [InlineData("Sign-off", DeploymentStepKinds.SignOffGate)]
    [InlineData("Revert deployable", DeploymentStepKinds.Rollback)]
    [InlineData("Migrate database", DeploymentStepKinds.SchemaMigration)]
    [InlineData("Update deployable", DeploymentStepKinds.DeployRevision)]
    [InlineData("Verify deployable", DeploymentStepKinds.HealthCheck)]
    [InlineData("Record restore point", DeploymentStepKinds.RestorePoint)]
    public void StepNamesClassifyWithoutTheProcessDefinition(string name, string kind)
        => Assert.Equal(kind, DeploymentStepKinds.Classify(name, null, null));

    internal static string Name(ObservedEvent fact) => ObservedFactKeys.Extract(fact).StepName!;
}

public sealed class DeploymentStepTranslationTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-11-30T01:20:00Z", System.Globalization.CultureInfo.InvariantCulture);

    private static ObservedEvent[] UiProdStepsAs(string deploymentId)
        => [.. TaskDetailsFixtures.UiProdSteps().Select(s =>
        {
            s.SubjectId = deploymentId;
            s.CorrelationId = deploymentId;
            return s;
        })];

    [Fact]
    public void StepFactsBecomeDeploymentStepsWithTheDiscoveredKinds()
    {
        var result = TranslationFixtures.Translate(UiProdStepsAs("Deployments-60604"));

        var steps = result.Events.Where(e => e.Type == DomainEventTypes.DeploymentStepCompleted && e.StepKind != StepKinds.SignOffGate).ToDictionary(e => e.StepName!);
        Assert.Equal(DeploymentStepKinds.SchemaMigration, steps["Migrate database"].StepKind);
        Assert.Equal(DeploymentStepKinds.DeployRevision, steps["Update deployable"].StepKind);
        Assert.Equal(DeploymentStepKinds.HealthCheck, steps["Verify deployable"].StepKind);
        Assert.Equal(DeploymentStepKinds.Rollback, steps["Revert deployable"].StepKind);
        Assert.Equal(StepOutcomes.Skipped, steps["Revert deployable"].Outcome);
        Assert.Equal(77.5, steps["Migrate database"].DurationSeconds!.Value, 1);
        Assert.Equal("Work Orders UI 2.4.2909 deployment to Prod: step 'Migrate database' passed", steps["Migrate database"].Title);
        Assert.All(result.Dispositions, d => Assert.NotEqual(TranslationOutcome.Unrecognized, d.Outcome));
    }

    [Fact]
    public void AFailedDeploymentNamesTheFailingStep()
    {
        var failed = TaskDetailsFixtures.WithStatus("details-ui-prod-success.json", "Migrate database", "Failed");
        var steps = OctopusTaskDetailsParser.Parse(failed, TaskDetailsFixtures.UiProd with { DeploymentId = "Deployments-12", StageName = "UAT", Version = "1.0.167" }, IngestionChannel.Poll, T0);

        var result = TranslationFixtures.Translate([
            .. steps,
            TranslationFixtures.Octopus("DeploymentFailed", "Deploy to UAT failed for cmdemo1-ui release 1.0.167 to UAT", "Deployments-12", "UAT", T0.AddMinutes(9))]);

        var deployment = Assert.Single(result.Events, e => e.Type == DomainEventTypes.DeploymentFailed);
        Assert.Equal(["Migrate database"], deployment.DecidingSteps);
        Assert.EndsWith("failed at Migrate database", deployment.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSignOffStepAndItsAnswerAreOneEventThatKeepsWhoAnswered()
    {
        var steps = UiProdStepsAs("Deployments-30");
        var answer = TranslationFixtures.Octopus("Modified", "Interruption submitted for cmdemo1-ui release 2.4.2909 to Prod", "Deployments-30", "Prod", T0.AddSeconds(49), user: "jeffrey", extraRelated: ["Interruptions-4"], submitted: true);

        foreach (var facts in new[] { [answer, .. steps], steps.Append(answer).ToArray() })
        {
            var result = TranslationFixtures.Translate(facts);
            var signOff = Assert.Single(result.Events, e => e.StepKind == StepKinds.SignOffGate);
            Assert.Equal("jeffrey", signOff.Actor);
            Assert.Contains("answered by jeffrey", signOff.Title, StringComparison.Ordinal);
            Assert.Equal(2, signOff.EvidenceKeys.Count);
        }
    }

    [Fact]
    public void TheStepTypeHasATranslationRule()
        => Assert.Contains(TranslationRules.All, r => r.Match == OctopusTaskDetailsParser.StepFinishedType && r.Action == RuleAction.Translate);
}

public sealed class OctopusStepDetailsPollTests : IAsyncLifetime, IAsyncDisposable
{
    private SqliteConnection _connection = null!;
    private EfTwinStore _store = null!;

    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TwinDbContext>().UseSqlite(_connection).Options;
        var factory = new Factory(options);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();
        }
        _store = new EfTwinStore(factory);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    async ValueTask IAsyncDisposable.DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task OnePollReadsTheStepsAndLaterPollsDoNotDuplicateThem()
    {
        var octopus = new StubOctopus();
        var capture = new CapturingPublisher();
        var sync = Sync(octopus, capture);

        await sync.SyncAsync(false, default);
        var steps = capture.Steps();
        Assert.Equal(12, steps.Count);
        Assert.Equal(1, octopus.DetailReads);
        Assert.Contains("tail=0", octopus.LastDetailQuery, StringComparison.Ordinal);

        await sync.SyncAsync(false, default);
        Assert.Equal(1, octopus.DetailReads);
        Assert.Equal(12, capture.Steps().Count);

        // After a restart the details are read again, but steps already in the journal are not captured again.
        await _store.AppendEventsIfNewAsync(steps, default);
        var restarted = Sync(octopus, capture);
        await restarted.SyncAsync(false, default);
        Assert.Equal(2, octopus.DetailReads);
        Assert.Equal(12, capture.Steps().Count);
    }

    [Fact]
    public async Task OldUnfinishedOrUnreadableTasksDoNotFailThePoll()
    {
        var octopus = new StubOctopus { DetailStatus = HttpStatusCode.InternalServerError };
        var capture = new CapturingPublisher();
        var sync = Sync(octopus, capture);

        await sync.SyncAsync(false, default);
        Assert.Empty(capture.Steps());
        Assert.Equal("ok", (await _store.GetCursorsAsync(default)).Single(c => c.SourceKey == "octopus").Status);

        octopus.DetailStatus = HttpStatusCode.OK;
        await sync.SyncAsync(false, default);
        Assert.Equal(12, capture.Steps().Count);

        var stale = new StubOctopus { CompletedAt = TaskDetailsFixtures.At.AddHours(-7) };
        await Sync(stale, new CapturingPublisher()).SyncAsync(false, default);
        Assert.Equal(0, stale.DetailReads);

        var running = new StubOctopus { State = "Executing" };
        await Sync(running, new CapturingPublisher()).SyncAsync(false, default);
        Assert.Equal(0, running.DetailReads);
    }

    [Fact]
    public async Task AtMostTheConfiguredNumberOfTasksAreReadPerPoll()
    {
        var octopus = new StubOctopus();
        var sync = Sync(octopus, new CapturingPublisher(), maxTasks: 0);
        await sync.SyncAsync(false, default);
        Assert.Equal(0, octopus.DetailReads);
    }

    [Fact]
    public async Task AnExtraInstanceScopesItsFactKeysAndWritesNoReadModels()
    {
        var capture = new CapturingPublisher();
        await Sync(new StubOctopus(), capture, scope: new OctopusInstanceScope("octopus:contoso")).SyncAsync(false, default);

        var facts = capture.All();
        Assert.NotEmpty(facts);
        Assert.All(facts, f => Assert.StartsWith("octopus:contoso|", f.IdempotencyKey, StringComparison.Ordinal));
        Assert.DoesNotContain(facts, StateObservations.IsStateEvent);

        var defaults = new CapturingPublisher();
        await Sync(new StubOctopus(), defaults).SyncAsync(false, default);
        Assert.Contains(defaults.All(), StateObservations.IsStateEvent);
        Assert.DoesNotContain(defaults.All(), f => f.IdempotencyKey.Contains('|', StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnExtraInstanceWithoutItsCredentialFailsWithTheReason()
    {
        var sync = Sync(new StubOctopus(), new CapturingPublisher(), scope: new OctopusInstanceScope("octopus:contoso"), apiKey: "");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncAsync(false, default));
        Assert.Contains("octopus:contoso", error.Message, StringComparison.Ordinal);
        Assert.Contains("credential", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHistoryBackfillPagesDeploymentsBackToItsWindowAndAPollReadsOnePage()
    {
        // ADR-066: 230 deployments, one every 2 hours, newest first. A full backfill inside a 10-day window pages back to the
        // window's start (120 deployments, two pages and the page that crosses it); a poll and a plain backfill read one page.
        var octopus = new PagedOctopus(TaskDetailsFixtures.At, count: 230, every: TimeSpan.FromHours(2));
        var window = new HistoryBackfillWindow();
        var capture = new CapturingPublisher();
        using (window.Open(TaskDetailsFixtures.At.AddDays(-10)))
        {
            await Sync(octopus, capture, history: window).SyncAsync(true, CancellationToken.None);
        }
        var deliveries = capture.All().Where(e => e.SubjectType == "delivery").Select(e => e.SubjectId).ToHashSet();
        Assert.Equal(121, deliveries.Count); // created at or after the window start: 0 h, 2 h, ... 240 h
        Assert.Contains("Deployments-120", deliveries);
        Assert.DoesNotContain("Deployments-121", deliveries);
        Assert.Equal(2, octopus.Pages("/deployments"));
        // Every delivery names its version: its release came from the paged release list, not its id.
        Assert.All(capture.All().Where(e => e.SubjectType == "delivery"), e => Assert.Contains("\"releaseVersion\":\"1.0.", e.PayloadJson, StringComparison.Ordinal));

        var poll = new PagedOctopus(TaskDetailsFixtures.At, count: 230, every: TimeSpan.FromHours(2));
        var polled = new CapturingPublisher();
        await Sync(poll, polled, history: window).SyncAsync(true, CancellationToken.None); // window closed: one page
        Assert.Equal(1, poll.Pages("/deployments"));
        Assert.Equal(100, polled.All().Count(e => e.SubjectType == "delivery"));
    }

    [Fact]
    public async Task ADeploymentOfAReleaseOlderThanTheReleasePageIsRecordedWithItsVersion()
    {
        // The poll reads 50 releases; a deployment of an older release reads that release by id (ADR-066), so its delivery
        // never flips between the release id and the version.
        var octopus = new PagedOctopus(TaskDetailsFixtures.At, count: 80, every: TimeSpan.FromHours(1));
        var capture = new CapturingPublisher();
        var sync = Sync(octopus, capture);
        await sync.SyncAsync(false, CancellationToken.None);
        var old = capture.All().Single(e => e.SubjectType == "delivery" && e.SubjectId == "Deployments-55");
        Assert.Contains("\"releaseVersion\":\"1.0.55\"", old.PayloadJson, StringComparison.Ordinal);
        var reads = octopus.SingleReleaseReads;
        Assert.True(reads > 0);

        // The next poll reuses the releases it read: no second read per poll.
        await sync.SyncAsync(false, CancellationToken.None);
        Assert.Equal(reads, octopus.SingleReleaseReads);
    }

    [Fact]
    public async Task AnOctopusRateLimitIsWaitedOutAndRetriedNotFailed()
    {
        // ADR-066: 429 with Retry-After: 0 on the first two reads of each list; the poll still completes.
        var octopus = new PagedOctopus(TaskDetailsFixtures.At, count: 5, every: TimeSpan.FromHours(1)) { RateLimitFirst = 2 };
        var capture = new CapturingPublisher();
        await Sync(octopus, capture).SyncAsync(false, CancellationToken.None);
        Assert.Equal(5, capture.All().Count(e => e.SubjectType == "delivery"));
        Assert.True(octopus.RateLimited >= 2);
        Assert.Equal("ok", (await _store.GetCursorsAsync(CancellationToken.None)).Single(c => c.SourceKey == "octopus").Status);
    }

    private OctopusSyncService Sync(HttpMessageHandler octopus, CapturingPublisher capture, int maxTasks = 10, OctopusInstanceScope? scope = null, string apiKey = "test-key", HistoryBackfillWindow? history = null)
    {
        var clock = new ManualClock(TaskDetailsFixtures.At);
        return new OctopusSyncService(
            new Factory(octopus),
            _store,
            new StateObservationPublisher(capture, _store, clock),
            new ObservedEventIntake(capture, _store, clock),
            Options.Create(new OctopusOptions { ApiKey = apiKey, StepDetailsMaxTasksPerPoll = maxTasks }),
            clock,
            NullLogger<OctopusSyncService>.Instance, PlatformDefinition.Default, scope, history);
    }

    private sealed class Factory : IDbContextFactory<TwinDbContext>, IHttpClientFactory
    {
        private readonly DbContextOptions<TwinDbContext>? _options;
        private readonly HttpMessageHandler? _handler;

        public Factory(DbContextOptions<TwinDbContext> options) => _options = options;

        public Factory(HttpMessageHandler handler) => _handler = handler;

        public TwinDbContext CreateDbContext() => new(_options!);

        public HttpClient CreateClient(string name) => new(_handler!, disposeHandler: false);
    }

    private sealed class CapturingPublisher : IIntakePublisher
    {
        private readonly List<RawIntakeEvent> _raw = [];

        public Task<IntakeReceipt> CaptureAsync(RawIntakeEvent rawEvent, CancellationToken ct)
        {
            _raw.Add(rawEvent);
            return Task.FromResult(new IntakeReceipt(rawEvent.Id, rawEvent.Body.Length));
        }

        public List<ObservedEvent> All()
            => [.. _raw.Where(r => r.Kind == IntakeKind.ObservedBatch)
                .SelectMany(r => JsonSerializer.Deserialize<List<ObservedEvent>>(r.Body, IntakeJson.Options) ?? [])];

        public List<ObservedEvent> Steps()
            => [.. _raw.Where(r => r.Kind == IntakeKind.ObservedBatch)
                .SelectMany(r => JsonSerializer.Deserialize<List<ObservedEvent>>(r.Body, IntakeJson.Options) ?? [])
                .Where(e => e.EventType == OctopusTaskDetailsParser.StepFinishedType)];
    }

    private sealed class StubOctopus : HttpMessageHandler
    {
        public int DetailReads { get; private set; }
        public string LastDetailQuery { get; private set; } = "";
        public HttpStatusCode DetailStatus { get; set; } = HttpStatusCode.OK;
        public string State { get; set; } = "Success";
        public DateTimeOffset CompletedAt { get; set; } = DateTimeOffset.Parse("2026-11-30T01:29:48Z", System.Globalization.CultureInfo.InvariantCulture);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            string? body = path switch
            {
                _ when path.EndsWith("/projects", StringComparison.Ordinal) => """{"Items":[{"Id":"Projects-981","Name":"cmdemo1-ui","Slug":"cmdemo1-ui"}]}""",
                _ when path.EndsWith("/environments", StringComparison.Ordinal) => """{"Items":[{"Id":"Environments-623","Name":"prod"}]}""",
                _ when path.EndsWith("/channels", StringComparison.Ordinal) => """{"Items":[]}""",
                _ when path.EndsWith("/releases", StringComparison.Ordinal) => """{"Items":[{"Id":"Releases-1","ProjectId":"Projects-981","Version":"2.4.2909"}]}""",
                _ when path.EndsWith("/deployments", StringComparison.Ordinal)
                    => """{"Items":[{"Id":"Deployments-60604","TaskId":"ServerTasks-12391811","ProjectId":"Projects-981","EnvironmentId":"Environments-623","ReleaseId":"Releases-1","Created":"2026-11-30T01:20:40Z"}]}""",
                _ when path.EndsWith("/tasks", StringComparison.Ordinal) && query.Contains("name=Deploy", StringComparison.Ordinal)
                    => $$$"""{"Items":[{"Id":"ServerTasks-12391811","State":"{{{State}}}","StartTime":"2026-11-30T01:20:49Z","CompletedTime":{{{(State == "Executing" ? "null" : $"\"{CompletedAt:O}\"")}}}}]}""",
                _ when path.EndsWith("/interruptions", StringComparison.Ordinal) => """{"Items":[]}""",
                _ when path.EndsWith("/events", StringComparison.Ordinal) => """{"Items":[]}""",
                _ when path.EndsWith("/tasks/ServerTasks-12391811/details", StringComparison.Ordinal) => Detail(query),
                _ => null
            };
            if (path.EndsWith("/details", StringComparison.Ordinal) && DetailStatus != HttpStatusCode.OK)
            {
                return Task.FromResult(new HttpResponseMessage(DetailStatus));
            }
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }

        private string Detail(string query)
        {
            if (DetailStatus == HttpStatusCode.OK)
            {
                DetailReads++;
                LastDetailQuery = query;
            }
            return TaskDetailsFixtures.Read("details-ui-prod-success.json");
        }
    }
    /// <summary>Octopus lists of <c>count</c> deployments, newest first, each of its own release, paged by take and skip.</summary>
    private sealed class PagedOctopus(DateTimeOffset now, int count, TimeSpan every) : HttpMessageHandler
    {
        private readonly Dictionary<string, int> _pages = new(StringComparer.Ordinal);

        public int SingleReleaseReads { get; private set; }

        /// <summary>How many of the first requests answer 429 with Retry-After: 0.</summary>
        public int RateLimitFirst { get; init; }

        public int RateLimited { get; private set; }
        private int _requests;

        public int Pages(string list) => _pages.GetValueOrDefault(list);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (++_requests <= RateLimitFirst)
            {
                RateLimited++;
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return Task.FromResult(limited);
            }
            var path = request.RequestUri!.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var take = int.TryParse(query["take"], out var t) ? t : 30;
            var skip = int.TryParse(query["skip"], out var k) ? k : 0;
            string At(int i) => (now - every * i).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            string Page(string list, Func<int, string> item)
            {
                _pages[list] = _pages.GetValueOrDefault(list) + 1;
                return $"{{\"Items\":[{string.Join(",", Enumerable.Range(skip, Math.Max(0, Math.Min(take, count - skip))).Select(item))}]}}";
            }
            string Release(int i) => $$"""{"Id":"Releases-{{i}}","ProjectId":"Projects-981","Version":"1.0.{{i}}","Assembled":"{{At(i)}}"}""";
            string? body = path switch
            {
                _ when path.EndsWith("/projects", StringComparison.Ordinal) => """{"Items":[{"Id":"Projects-981","Name":"cmdemo1-ui","Slug":"cmdemo1-ui"}]}""",
                _ when path.EndsWith("/environments", StringComparison.Ordinal) => """{"Items":[{"Id":"Environments-623","Name":"prod"}]}""",
                _ when path.EndsWith("/channels", StringComparison.Ordinal) => """{"Items":[]}""",
                _ when path.Contains("/releases/Releases-", StringComparison.Ordinal) => SingleRelease(path),
                _ when path.EndsWith("/releases", StringComparison.Ordinal) => Page("/releases", Release),
                _ when path.EndsWith("/deployments", StringComparison.Ordinal) => Page("/deployments", i =>
                    $$"""{"Id":"Deployments-{{i}}","TaskId":"ServerTasks-{{i}}","ProjectId":"Projects-981","EnvironmentId":"Environments-623","ReleaseId":"Releases-{{i}}","Created":"{{At(i)}}"}"""),
                _ when path.EndsWith("/tasks", StringComparison.Ordinal) && query["name"] == "Deploy" => Page("/tasks", i =>
                    $$"""{"Id":"ServerTasks-{{i}}","State":"Success","QueueTime":"{{At(i)}}","StartTime":"{{At(i)}}","CompletedTime":"{{At(i)}}"}"""),
                _ when path.EndsWith("/interruptions", StringComparison.Ordinal) => """{"Items":[]}""",
                _ when path.EndsWith("/events", StringComparison.Ordinal) => """{"Items":[]}""",
                _ => null
            };
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });

            string SingleRelease(string p)
            {
                SingleReleaseReads++;
                return Release(int.Parse(p[(p.LastIndexOf('-') + 1)..], System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }
}
