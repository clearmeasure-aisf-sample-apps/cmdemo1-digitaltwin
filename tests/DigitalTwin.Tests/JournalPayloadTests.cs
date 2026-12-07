using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DigitalTwin.Core.Intake;
using DigitalTwin.Core.Normalization;
using DigitalTwin.Core.Observation;
using DigitalTwin.Core.Projections;
using DigitalTwin.Core.Translation;
using Xunit;
using F = DigitalTwin.Tests.Infrastructure.TwinStateFixtures;

namespace DigitalTwin.Tests;

public sealed class JournalPayloadTests
{
    [Fact]
    public void LargeSourcePayloadsAreReplacedByAStubButStatePayloadsAreKept()
    {
        var padding = new string('x', 10_000);
        var body = $$$"""{"zen":"{{{padding}}}","repository":{"name":"cmdemo1-workorders","full_name":"clearmeasure-aisf-sample-apps/cmdemo1-workorders"}}""";
        var webhook = RawIntakeEvent.ForWebhook(EventSourceKind.GitHub, IntakeKind.GitHubWebhook, body,
            [new("X-GitHub-Event", "ping"), new("X-GitHub-Delivery", "big-1")], F.T0);

        var journaled = Assert.Single(IntakeNormalizer.Normalize(webhook));
        Assert.True(journaled.PayloadJson.Length <= JournalPayload.MaxChars);
        using var stub = JsonDocument.Parse(journaled.PayloadJson);
        Assert.True(stub.RootElement.GetProperty("omitted").GetBoolean());
        Assert.Equal(Encoding.UTF8.GetByteCount(body), stub.RootElement.GetProperty("bytes").GetInt32());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body))), stub.RootElement.GetProperty("sha256").GetString());

        var resources = Enumerable.Range(0, 60).Select(i => F.Resource($"ca-cmdemo1-{i}")).ToList();
        var state = StateObservations.ToEvent(StateKinds.AzureResource, "azure", resources, "hash", EventSourceKind.Azure, F.T0);
        Assert.True(state.PayloadJson.Length > JournalPayload.MaxChars);
        var batch = RawIntakeEvent.ForObservedBatch([state], EventSourceKind.Azure, IngestionChannel.Poll, F.T0);
        Assert.Equal(state.PayloadJson, Assert.Single(IntakeNormalizer.Normalize(batch)).PayloadJson);
    }

    private const string Repo = "\"repository\":{\"name\":\"cmdemo1-dashboard\",\"full_name\":\"clearmeasure-aisf-sample-apps/cmdemo1-dashboard\"}";
    private static readonly DateTimeOffset Finished = DateTimeOffset.Parse("2026-12-07T03:25:47Z", System.Globalization.CultureInfo.InvariantCulture);

    private static ObservedEvent Journaled(string eventName, string delivery, string body)
    {
        var raw = RawIntakeEvent.ForWebhook(EventSourceKind.GitHub, IntakeKind.GitHubWebhook, body,
            [new("X-GitHub-Event", eventName), new("X-GitHub-Delivery", delivery)], Finished);
        var journaled = Assert.Single(IntakeNormalizer.Normalize(raw));
        Assert.True(journaled.PayloadJson.Length <= JournalPayload.MaxChars, "the payload was bounded");
        journaled.Id = Math.Abs(delivery.GetHashCode(StringComparison.Ordinal)) + 1;
        return journaled;
    }

    [Fact]
    public void ALargeWorkflowJobStubStillGivesTheBuildStepItsNameKindBuildIdAndDuration()
    {
        var body = $$$"""
            {"action":"completed","workflow_job":{"id":146375985524,"run_id":47741549528,"run_attempt":1,"workflow_name":"Build","name":"ci / Integration build",
             "conclusion":"success","head_sha":"93204e384d41f192086b63d1d1561e51fe0d6f61","head_branch":"master","started_at":"2026-12-07T03:11:50Z",
             "completed_at":"2026-12-07T03:16:04Z","steps":[{"name":"{{{new string('s', 9_000)}}}"}]},{{{Repo}}}}
            """;
        var job = Journaled("workflow_job", "big-job-1", body);

        var keys = ObservedFactKeys.Extract(job);
        Assert.Equal("ci / Integration build", keys.StepName);
        Assert.Equal(146375985524, keys.JobId);
        Assert.Equal(47741549528, keys.RunId);
        Assert.Equal("Build", keys.WorkflowName);

        var step = Assert.Single(TranslationFixtures.Translate(job).Events);
        Assert.Equal(DomainEventTypes.BuildStepCompleted, step.Type);
        Assert.Equal("ci / Integration build", step.StepName);
        Assert.Equal("Health Dashboard build step 'ci / Integration build' passed", step.Title);
        Assert.Equal("cmdemo1-dashboard:run:47741549528:1", step.BuildId);
        Assert.Equal(TranslationRules.ClassifyBuildStep("ci / Integration build"), step.StepKind);
        Assert.Equal(254, step.DurationSeconds);
    }

    [Fact]
    public void ALargeWorkflowRunStubStillGivesTheBuildItsPullRequestWorkflowNameAndDuration()
    {
        var body = $$$"""
            {"action":"completed","workflow_run":{"id":47740667681,"name":"Build","status":"completed","conclusion":"success","head_sha":"b39a92687d2f68e8ad002d518918fe40886a02cb",
             "head_branch":"factory-bot/twin-event-validation-comment","run_attempt":1,"run_started_at":"2026-12-07T03:11:36Z","updated_at":"2026-12-07T03:18:45Z",
             "pull_requests":[{"number":3291}],"display_title":"{{{new string('t', 9_000)}}}"},{{{Repo}}}}
            """;
        var run = Journaled("workflow_run", "big-run-1", body);

        var build = Assert.Single(TranslationFixtures.Translate(run).Events);

        Assert.Equal(DomainEventTypes.BuildSucceeded, build.Type);
        Assert.Equal(3291, build.PullRequest);
        Assert.Equal("Build", build.StepName);
        Assert.Equal(429, build.DurationSeconds);
        Assert.Equal("cmdemo1-dashboard:run:47740667681:1", build.BuildId);
    }

    [Fact]
    public void ALargeMetricsCheckStubStillGivesTheStepItsMetrics()
    {
        var summary = BuildStepMetricsTests.Report("unit-tests", "tests", 102, """ "suite":"unit","tests":{"passed":1198,"failed":2,"skipped":0} """)
            + new string('n', 9_000);
        var body = JsonSerializer.Serialize(new
        {
            action = "completed",
            check_run = new
            {
                id = 9001,
                name = "metrics / unit-tests",
                status = "completed",
                conclusion = "failure",
                head_sha = "abcdef1234567890",
                started_at = "2026-12-07T03:10:00Z",
                completed_at = "2026-12-07T03:10:30Z",
                html_url = "https://github.com/clearmeasure-aisf-sample-apps/cmdemo1-dashboard/runs/9001",
                output = new { title = "metrics / unit-tests", summary },
                check_suite = new { head_branch = "main" }
            },
            repository = new { name = "cmdemo1-dashboard", full_name = "clearmeasure-aisf-sample-apps/cmdemo1-dashboard" }
        });
        var facts = RawIntakeEvent.ForWebhook(EventSourceKind.GitHub, IntakeKind.GitHubWebhook, body,
            [new("X-GitHub-Event", "check_run"), new("X-GitHub-Delivery", "big-check-1")], Finished);
        var journaled = IntakeNormalizer.Normalize(facts);
        Assert.All(journaled, f => Assert.True(f.PayloadJson.Length <= JournalPayload.MaxChars));
        var metricsFact = Assert.Single(journaled, f => f.EventType == GitHubEventNormalizer.BuildMetricsEventType);
        metricsFact.Id = 4242;

        var step = Assert.Single(TranslationFixtures.Translate(metricsFact).Events);

        Assert.Equal("unit-tests", step.StepName);
        Assert.Equal(StepKinds.UnitTests, step.StepKind);
        Assert.Equal(new TestCounts(1198, 2, 0), step.Metrics!.Tests);
        Assert.Equal("cmdemo1-dashboard:run:102:1", step.BuildId);
    }

    [Fact]
    public void AStubWithoutKeysTranslatesToNoKeysInsteadOfThrowing()
    {
        var keys = ObservedFactKeys.Extract(new ObservedEvent
        {
            Source = EventSourceKind.GitHub,
            SubjectType = "taskRun",
            PayloadJson = """{"omitted":true,"reason":"source payload kept in the raw intake table","bytes":5000}"""
        });

        Assert.Equal(FactKeys.None, keys);
    }
}
