using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Orchestration;
using PiAgent.Orchestration.State;
using PiAgent.Persistence;
using PiAgent.Publisher;
using PiAgent.RunWorker;
using PiAgent.RunWorker.Docker;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Workflow.Tests;

/// <summary>
/// Exercises the production EventLog, Orchestrator and Run Worker consumers against
/// PostgreSQL. Only the external container engine is replaced; no agent process starts.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowRunWorkerPipelineTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);
    private readonly PostgresFixture _fx;
    private readonly RecordingProvisioner _provisioner = new();
    private readonly RecordingGithubWriteApi _github = new();
    private readonly string _workspaceRoot = Path.Combine(
        Path.GetTempPath(), "pi-agent-workflow-tests", Guid.NewGuid().ToString("N"));
    private IHost? _host;

    public WorkflowRunWorkerPipelineTests(PostgresFixture fx)
    {
        _fx = fx;
    }

    public async Task InitializeAsync()
    {
        await using (var command = _fx.DataSource.CreateCommand("""
            TRUNCATE TABLE
                events,
                dead_letter,
                publish_marker,
                run_container,
                orch_run,
                orch_task,
                orch_workflow
            RESTART IDENTITY CASCADE
            """))
        {
            await command.ExecuteNonQueryAsync();
        }

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["EventLog:PollIntervalSeconds"] = "1",
            ["EventLog:VisibilityTimeoutSeconds"] = "30",
            ["EventLog:MaxAttempts"] = "3",
            ["EventLog:Batch"] = "10",
            ["Workers:Orchestrator:Enabled"] = "true",
            ["Workers:RunWorker:Enabled"] = "true",
            ["Workers:Publisher:Enabled"] = "true",
            ["Orchestrator:PlanApprovalRequired"] = "false",
            ["Orchestrator:ManualAcceptanceRequired"] = "true",
            ["Orchestrator:MaxReviewRounds"] = "0",
            ["RunWorker:WorkspaceRoot"] = _workspaceRoot,
            ["RunWorker:SecretsDir"] = "",
            ["RunWorker:SecretsHostDir"] = "",
            ["PI_AGENT_CONFIG_DIR"] = Path.Combine(
                Path.GetTempPath(), "pi-agent-workflow-tests", Guid.NewGuid().ToString("N")),
        };

        _host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(settings))
            .ConfigureServices((context, services) =>
            {
                services.AddEventLog(context.Configuration);
                WorkflowTestServices.UseSharedEventLog(services, _fx);
                services.AddPiPersistence(context.Configuration);
                services.AddOrchestrator(context.Configuration);
                services.AddPublisher(context.Configuration);
                services.AddRunWorker(context.Configuration);
                services.RemoveAll<IGithubWriteApi>();
                services.AddSingleton<IGithubWriteApi>(_github);
                services.RemoveAll<IContainerProvisioner>();
                services.AddSingleton<IContainerProvisioner>(_provisioner);
            })
            .Build();

        await _host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
            _host = null;
        }

        if (Directory.Exists(_workspaceRoot))
            Directory.Delete(_workspaceRoot, recursive: true);
    }

    [Fact]
    public async Task Scheduled_run_is_provisioned_then_completed_through_the_real_consumers()
    {
        const long itemNumber = 201;
        var log = _host!.Services.GetRequiredService<IEventLog>();

        await log.AppendAsync(Command(itemNumber), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 1,
            "one RunScheduled event",
            events => $"RunScheduled count: {events.Length}");

        var processing = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunProcessing>().ToArray(),
            events => events.Length == 1,
            "Run Worker to provision the scheduled Run",
            events => $"RunProcessing count: {events.Length}");

        var runScheduled = Assert.Single(scheduled);
        Assert.Single(processing);
        var firstPlan = Assert.Single(_provisioner.Plans);
        Assert.Equal("agent-planner:latest", firstPlan.Image);
        Assert.Contains(_workspaceRoot + "/run-" + runScheduled.RunId + "/workspace:/workspace",
            firstPlan.Binds);

        var runInput = runScheduled.Input;
        Assert.False(string.IsNullOrWhiteSpace(runInput.SessionId));

        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var current = await EventuallyAsync(
            () => ReadStateAsync(state, runScheduled.RunId!.Value),
            value => value.Run.Status == RunStatuses.Processing
                && value.Task.Status == TaskStatuses.Processing,
            "Orchestrator to observe RunProcessing",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");

        // Simulate the callback row produced by the Bridge. The event then traverses
        // the real Run Worker consumer and the real OrchestratorAgent consumer.
        await log.AppendAsync(new AgentCallback
        {
            RunId = runScheduled.RunId,
            TaskId = runScheduled.TaskId,
            WorkflowId = runScheduled.WorkflowId,
            Route = "tool",
            EventId = "workflow-test-tool-call",
            Body = JsonSerializer.Serialize(new
            {
                sessionId = runInput.SessionId,
                eventId = "workflow-test-tool-call",
                toolName = "save_plan",
                args = new
                {
                    goals = "Exercise the event pipeline",
                    scope = "Workflow integration tests",
                    acceptanceCriteria = "The plan event is persisted",
                    steps = new[] { "Provision a fake container", "Deliver callbacks" },
                },
            }),
        }, CancellationToken.None);

        var publishedComments = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishComment>().ToArray(),
            events => events.Length == 1,
            "OrchestratorAgent to process PlanSaved",
            events => $"PublishComment count: {events.Length}");

        await EventuallyAsync(
            () => Task.FromResult(_github.Comments.Count),
            count => count == 1,
            "Publisher to publish the plan comment through the fake GitHub API",
            count => $"GitHub comment calls: {count}");

        // Re-appending the same publication intent must pass through the real Publisher
        // consumer but must not repeat the external side effect (marker-key idempotency).
        await log.AppendAsync(publishedComments[0], CancellationToken.None);
        await EventuallyAsync(
            ProcessedPublishCommentCountAsync,
            count => count == 2,
            "Publisher to acknowledge the duplicate publication event",
            count => $"processed PublishComment count: {count}");
        Assert.Single(_github.Comments);

        var workflow = await ReadWorkflowAsync(state, runScheduled.WorkflowId!.Value);
        Assert.True(workflow.PlanApproved);

        await log.AppendAsync(new AgentCallback
        {
            RunId = runScheduled.RunId,
            TaskId = runScheduled.TaskId,
            WorkflowId = runScheduled.WorkflowId,
            Route = "completed",
            EventId = "workflow-test-terminal",
            Body = JsonSerializer.Serialize(new
            {
                sessionId = runInput.SessionId,
                result = new { branch = (string?)null, commitSha = (string?)null },
            }),
        }, CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunCompleted>().ToArray(),
            events => events.Length == 1,
            "Run Worker to settle the terminal callback",
            events => $"RunCompleted count: {events.Length}");

        current = await EventuallyAsync(
            () => ReadStateAsync(state, runScheduled.RunId!.Value),
            value => value.Run.Status == RunStatuses.Succeeded
                && value.Task.Status == TaskStatuses.Succeeded,
            "Orchestrator to settle the Run and Task",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");

        Assert.Equal(WorkflowStatuses.Active, current.Workflow.Status);
        Assert.Empty(await _host.Services.GetRequiredService<RunRegistryStore>()
            .LoadUnfinishedAsync());
        Assert.Single(_provisioner.StoppedContainers);
    }

    [Fact]
    public async Task Implement_run_publishes_a_pr_then_review_approves_it_and_schedules_testing()
    {
        const long itemNumber = 205;
        const string agentBranch = "agent/workflow-test-205";
        const string headSha = "c0ffee205";
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        await log.AppendAsync(Command(itemNumber) with
        {
            Command = "/code",
            Text = "/code",
        }, CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Orchestrator to schedule the Implement Run",
            events => $"RunScheduled count: {events.Length}");

        var implementRun = Assert.Single(scheduled);
        Assert.Equal("coder", implementRun.Input.Profile);
        await WaitForRunProcessingAsync(implementRun);

        await log.AppendAsync(new AgentCallback
        {
            RunId = implementRun.RunId,
            TaskId = implementRun.TaskId,
            WorkflowId = implementRun.WorkflowId,
            Route = "completed",
            EventId = "workflow-implement-completed",
            Body = JsonSerializer.Serialize(new
            {
                sessionId = implementRun.Input.SessionId,
                result = new { branch = agentBranch, commitSha = headSha },
            }),
        }, CancellationToken.None);

        var publishedPrs = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishPr>()
                .Where(e => e.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Orchestrator to request PR publication after Implement completion",
            events => $"PublishPr count: {events.Length}");

        var publishPr = Assert.Single(publishedPrs);
        Assert.Equal(agentBranch, publishPr.HeadBranch);
        Assert.Equal("main", publishPr.BaseBranch);
        Assert.Null(publishPr.PrNumber);

        await EventuallyAsync(
            () => Task.FromResult(_github.PullRequests.Count),
            count => count == 1,
            "Publisher to create the PR through the fake GitHub API",
            count => $"GitHub PR creation calls: {count}");

        var publishedPr = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PrPublished>()
                .Where(e => e.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Publisher to announce the actual PR number",
            events => $"PrPublished count: {events.Length}");
        Assert.Equal(456, Assert.Single(publishedPr).PrNumber);
        Assert.Single(_github.PullRequests);

        await log.AppendAsync(publishPr, CancellationToken.None);
        await EventuallyAsync(
            () => ProcessedPublicationCountAsync(nameof(PublishPr), publishPr.IdempotencyKey),
            count => count == 2,
            "Publisher to acknowledge duplicate PR publication without repeating the side effect",
            count => $"processed PublishPr count: {count}");
        Assert.Single(_github.PullRequests);

        var scheduledWithReview = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Publisher and Orchestrator to create the Review Run after PR publication",
            events => $"RunScheduled count: {events.Length}");

        var reviewRun = scheduledWithReview[1];
        Assert.Equal("reviewer", reviewRun.Input.Profile);
        Assert.Equal<long?>(456, reviewRun.Input.PrNumber);
        Assert.Equal(headSha, reviewRun.Input.ReviewHeadSha);
        await WaitForRunProcessingAsync(reviewRun);

        var implementState = await ReadStateAsync(state, implementRun.RunId!.Value);
        Assert.Equal(RunStatuses.Succeeded, implementState.Run.Status);
        Assert.Equal(TaskStatuses.Succeeded, implementState.Task.Status);
        Assert.Equal(agentBranch, implementState.Workflow.AgentBranch);
        Assert.Equal(headSha, implementState.Workflow.HeadSha);
        Assert.Equal<long?>(456, implementState.Workflow.HeadPrNumber);

        await log.AppendAsync(CompletedCallback(reviewRun, "workflow-review-completed"), CancellationToken.None);

        var publishedReviews = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishReview>().ToArray(),
            events => events.Length == 1,
            "Orchestrator to publish an approval after a clean Review Run",
            events => $"PublishReview count: {events.Length}");

        var publishReview = Assert.Single(publishedReviews);
        Assert.Equal(456, publishReview.PrNumber);
        Assert.Equal("APPROVE", publishReview.Verdict);

        await EventuallyAsync(
            () => Task.FromResult(_github.Reviews.Count),
            count => count == 1,
            "Publisher to submit the review through the fake GitHub API",
            count => $"GitHub review calls: {count}");

        var scheduledWithTesting = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 3,
            "Orchestrator to schedule the TestDesign Run after Review",
            events => $"RunScheduled count: {events.Length}");

        var testingRun = scheduledWithTesting[2];
        Assert.Equal("testing", testingRun.Input.Profile);
        Assert.NotEqual(reviewRun.TaskId, testingRun.TaskId);
        await WaitForRunProcessingAsync(testingRun);

        await log.AppendAsync(publishReview, CancellationToken.None);
        await EventuallyAsync(
            () => ProcessedPublicationCountAsync(nameof(PublishReview), publishReview.IdempotencyKey),
            count => count == 2,
            "Publisher to acknowledge duplicate review publication without repeating the side effect",
            count => $"processed PublishReview count: {count}");
        Assert.Single(_github.Reviews);

        var reviewState = await ReadStateAsync(state, reviewRun.RunId!.Value);
        Assert.Equal(RunStatuses.Succeeded, reviewState.Run.Status);
        Assert.Equal(TaskStatuses.Succeeded, reviewState.Task.Status);
        Assert.Equal(3, _provisioner.Plans.Count);
        Assert.Single(_github.PullRequests);
        Assert.Single(_github.Reviews);
    }

    [Fact]
    public async Task Review_changes_park_the_review_task_when_the_review_round_cap_is_reached()
    {
        const long itemNumber = 211;
        const string agentBranch = "agent/review-cap-211";
        const string headSha = "review-cap-head-211";
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        await log.AppendAsync(Command(itemNumber) with
        {
            Command = "/code",
            Text = "/code",
        }, CancellationToken.None);

        var initial = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Orchestrator to schedule the initial Implement Run",
            events => $"RunScheduled count: {events.Length}");
        var implementRun = Assert.Single(initial);
        Assert.Equal("coder", implementRun.Input.Profile);
        await WaitForRunProcessingAsync(implementRun);

        await log.AppendAsync(
            CompletedCallback(implementRun, "workflow-review-cap-implement", agentBranch, headSha),
            CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishPr>()
                .Any(e => e.ItemNumber == itemNumber),
            published => published,
            "Orchestrator to request PR publication",
            published => $"PR publication requested: {published}");

        await EventuallyAsync(
            () => Task.FromResult(_github.PullRequests.Count),
            count => count == 1,
            "Publisher to create the PR",
            count => $"GitHub PR calls: {count}");

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Publisher and Orchestrator to schedule Review",
            events => $"RunScheduled count: {events.Length}");
        var reviewRun = scheduled[1];
        Assert.Equal("reviewer", reviewRun.Input.Profile);
        await WaitForRunProcessingAsync(reviewRun);

        await log.AppendAsync(new ReviewCommentsSubmitted
        {
            Owner = "workflow-tests",
            Repo = "fixture",
            ItemNumber = itemNumber,
            PrNumber = 456,
            WorkflowId = reviewRun.WorkflowId,
            TaskId = reviewRun.TaskId,
            RunId = reviewRun.RunId,
            Comments =
            [
                new ReviewFinding("src/App.cs", 42, "high", "The change introduces a regression."),
            ],
        }, CancellationToken.None);
        await log.AppendAsync(
            CompletedCallback(reviewRun, "workflow-review-cap-completed"),
            CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishReview>()
                .Any(e => e.RunId == reviewRun.RunId && e.Verdict == "REQUEST_CHANGES"),
            published => published,
            "Orchestrator to publish the requested changes verdict",
            published => $"REQUEST_CHANGES published: {published}");

        await EventuallyAsync(
            () => Task.FromResult(_github.Reviews.Count),
            count => count == 1,
            "Publisher to submit the review changes",
            count => $"GitHub review calls: {count}");

        var final = await EventuallyAsync(
            () => ReadStateAsync(state, reviewRun.RunId!.Value),
            value => value.Task.Status == TaskStatuses.WaitingForHuman,
            "Orchestrator to park the Review Task after the round cap",
            value => $"Task={value.Task.Status}, Run={value.Run.Status}");

        Assert.Equal(RunStatuses.Succeeded, final.Run.Status);
        Assert.Equal(TaskTypes.Review, final.Task.Type);
        Assert.Equal(WorkflowStatuses.Active, final.Workflow.Status);
        Assert.Single(await _fx.AppendedAsync(),
            e => e is PublishComment notification
                && notification.EntityNumber == itemNumber
                && notification.Body.Contains("review round cap reached", StringComparison.Ordinal));
        Assert.Equal(2, (await _fx.AppendedAsync()).OfType<RunScheduled>()
            .Count(e => e.Input.ItemNumber == itemNumber));
        Assert.Single(_github.PullRequests);
        Assert.Single(_github.Reviews);
    }

    [Fact]
    public async Task Test_results_require_explicit_manual_acceptance()
    {
        const long itemNumber = 212;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        await log.AppendAsync(Command(itemNumber) with
        {
            Command = "/test",
            Text = "/test",
        }, CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Orchestrator to schedule the TestDesign Run",
            events => $"RunScheduled count: {events.Length}");
        var testingRun = Assert.Single(scheduled);
        Assert.Equal("testing", testingRun.Input.Profile);
        await WaitForRunProcessingAsync(testingRun);

        await log.AppendAsync(new TestsPassed
        {
            Owner = "workflow-tests",
            Repo = "fixture",
            ItemNumber = itemNumber,
            WorkflowId = testingRun.WorkflowId,
            TaskId = testingRun.TaskId,
            RunId = testingRun.RunId,
            Summary = "All acceptance checks passed.",
        }, CancellationToken.None);
        await log.AppendAsync(
            CompletedCallback(testingRun, "workflow-manual-acceptance-tests-completed"),
            CancellationToken.None);

        var awaitingAcceptance = await EventuallyAsync(
            () => Task.FromResult(_github.Comments.FirstOrDefault(comment =>
                comment.Body.Contains("awaiting manual acceptance", StringComparison.Ordinal))),
            comment => comment is not null,
            "Publisher to notify that tests passed and manual acceptance is required",
            comment => $"acceptance notification published: {comment is not null}");
        Assert.NotNull(awaitingAcceptance);

        var completedRun = await EventuallyAsync(
            () => ReadStateAsync(state, testingRun.RunId!.Value),
            value => value.Run.Status == RunStatuses.Succeeded
                && value.Task.Status == TaskStatuses.Succeeded,
            "Orchestrator to settle the TestDesign Run without completing the Workflow",
            value => $"Workflow={value.Workflow.Status}, Task={value.Task.Status}, Run={value.Run.Status}");

        Assert.Equal(WorkflowStatuses.Active, completedRun.Workflow.Status);
        Assert.Single(await _fx.AppendedAsync(),
            e => e is RunScheduled scheduledRun && scheduledRun.Input.ItemNumber == itemNumber);

        await log.AppendAsync(new UserDecision
        {
            Owner = "workflow-tests",
            Repo = "fixture",
            ItemNumber = itemNumber,
            Kind = DecisionKind.TestsAccepted,
            Author = "tester",
            Text = "Accepted",
        }, CancellationToken.None);

        var accepted = await EventuallyAsync(
            () => Task.FromResult(_github.Comments.FirstOrDefault(comment =>
                comment.Body.Contains("workflow completed", StringComparison.Ordinal))),
            comment => comment is not null,
            "Publisher to publish the final acceptance notification after TestsAccepted",
            comment => $"final acceptance notification published: {comment is not null}");
        Assert.NotNull(accepted);
        Assert.Equal(2, _github.Comments.Count(comment => comment.EntityNumber == itemNumber));
        Assert.Single(await _fx.AppendedAsync(),
            e => e is RunScheduled scheduledRun && scheduledRun.Input.ItemNumber == itemNumber);

        var finalWorkflow = await ReadWorkflowAsync(state, testingRun.WorkflowId!.Value);
        Assert.Equal(WorkflowStatuses.Active, finalWorkflow.Status);
    }

    [Fact]
    public async Task User_cancel_stops_the_running_container_and_cancels_the_workflow_task_and_run()
    {
        const long itemNumber = 209;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var run = await StartPlanRunAsync(itemNumber);

        await log.AppendAsync(new UserCancel
        {
            Owner = "workflow-tests",
            Repo = "fixture",
            ItemNumber = itemNumber,
            Author = "tester",
            Reason = "The work is no longer needed.",
        }, CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunStopRequested>()
                .Count(e => e.RunId == run.RunId),
            count => count == 1,
            "Orchestrator to request stopping the cancelled Run",
            count => $"RunStopRequested count: {count}");

        var final = await EventuallyAsync(
            () => ReadStateAsync(state, run.RunId!.Value),
            value => value.Workflow.Status == WorkflowStatuses.Cancelled
                && value.Task.Status == TaskStatuses.Cancelled
                && value.Run.Status == RunStatuses.Cancelled,
            "Run Worker and Orchestrator to settle cancellation",
            value => $"Workflow={value.Workflow.Status}, Task={value.Task.Status}, Run={value.Run.Status}");

        Assert.Equal(WorkflowStatuses.Cancelled, final.Workflow.Status);
        Assert.Equal(TaskStatuses.Cancelled, final.Task.Status);
        Assert.Equal(RunStatuses.Cancelled, final.Run.Status);
        Assert.Contains(_provisioner.StoppedContainers,
            container => container == $"fake-container-pi-session-{run.RunId}");
        Assert.Single(await _fx.AppendedAsync(),
            e => e is RunCancelled cancelled && cancelled.RunId == run.RunId);

        // A terminal callback may arrive after cancellation has already won the race.
        const string lateEventId = "workflow-cancelled-run-late-completion";
        await log.AppendAsync(CompletedCallback(run, lateEventId), CancellationToken.None);
        await EventuallyAsync(
            () => IsCallbackProcessedAsync(run.RunId!.Value, lateEventId),
            processed => processed,
            "Run Worker to acknowledge the late completion callback",
            processed => $"callback processed: {processed}");

        var afterLateCallback = await ReadStateAsync(state, run.RunId!.Value);
        Assert.Equal(RunStatuses.Cancelled, afterLateCallback.Run.Status);
        Assert.Equal(TaskStatuses.Cancelled, afterLateCallback.Task.Status);
        Assert.Equal(WorkflowStatuses.Cancelled, afterLateCallback.Workflow.Status);
        Assert.DoesNotContain(await _fx.AppendedAsync(),
            e => e is RunCompleted completed && completed.RunId == run.RunId);
    }

    [Fact]
    public async Task Closing_the_issue_stops_the_running_container_and_closes_the_workflow()
    {
        const long itemNumber = 210;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var run = await StartPlanRunAsync(itemNumber);

        await log.AppendAsync(new ItemClosed
        {
            Owner = "workflow-tests",
            Repo = "fixture",
            Number = itemNumber,
        }, CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunStopRequested>()
                .Count(e => e.RunId == run.RunId),
            count => count == 1,
            "Orchestrator to request stopping the Run for a closed Issue",
            count => $"RunStopRequested count: {count}");

        var final = await EventuallyAsync(
            () => ReadStateAsync(state, run.RunId!.Value),
            value => value.Workflow.Status == WorkflowStatuses.Closed
                && value.Task.Status == TaskStatuses.Cancelled
                && value.Run.Status == RunStatuses.Cancelled,
            "Run Worker and Orchestrator to settle the closed Workflow",
            value => $"Workflow={value.Workflow.Status}, Task={value.Task.Status}, Run={value.Run.Status}");

        Assert.Equal(WorkflowStatuses.Closed, final.Workflow.Status);
        Assert.Equal(TaskStatuses.Cancelled, final.Task.Status);
        Assert.Equal(RunStatuses.Cancelled, final.Run.Status);
        Assert.Contains(_provisioner.StoppedContainers,
            container => container == $"fake-container-pi-session-{run.RunId}");
        Assert.Single(await _fx.AppendedAsync(),
            e => e is RunCancelled cancelled && cancelled.RunId == run.RunId);
    }

    [Fact]
    public async Task Missing_profile_image_fails_before_provisioning_and_the_orchestrator_retries_when_it_is_available()
    {
        const long itemNumber = 208;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        _provisioner.ImageExists = false;

        await log.AppendAsync(Command(itemNumber), CancellationToken.None);

        var firstScheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Orchestrator to schedule the initial Run",
            events => $"RunScheduled count: {events.Length}");
        var firstRun = Assert.Single(firstScheduled);

        var failures = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunFailed>()
                .Where(e => e.RunId == firstRun.RunId).ToArray(),
            events => events.Length == 1,
            "Run Worker to fail before provisioning because the profile image is missing",
            events => $"RunFailed count: {events.Length}");
        Assert.Contains("image missing", Assert.Single(failures).Cause);
        Assert.Empty(_provisioner.Plans);
        Assert.Empty(_provisioner.StoppedContainers);

        // Make the image available before the Orchestrator's retry reaches Run Worker.
        _provisioner.ImageExists = true;

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Orchestrator to retry the provisioning failure",
            events => $"RunScheduled count: {events.Length}");

        var retry = scheduled[1];
        Assert.Equal(firstRun.TaskId, retry.TaskId);
        Assert.NotEqual(firstRun.RunId, retry.RunId);
        await WaitForRunProcessingAsync(retry);

        var previous = await ReadStateAsync(state, firstRun.RunId!.Value);
        var current = await EventuallyAsync(
            () => ReadStateAsync(state, retry.RunId!.Value),
            value => value.Run.Status == RunStatuses.Processing
                && value.Task.Status == TaskStatuses.Processing,
            "Orchestrator to process RunProcessing for the retried Run",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");
        Assert.Equal(RunStatuses.Failed, previous.Run.Status);
        Assert.Equal(TaskStatuses.Processing, current.Task.Status);
        Assert.Equal(RunStatuses.Processing, current.Run.Status);
        Assert.Single(_provisioner.Plans);
    }

    [Fact]
    public async Task Provisioning_exception_fails_the_run_and_the_orchestrator_retries_successfully()
    {
        const long itemNumber = 209;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        _provisioner.CreateContainerException = new DockerProvisioningException("simulated create failure");

        await log.AppendAsync(Command(itemNumber), CancellationToken.None);

        var firstScheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Orchestrator to schedule the initial Run",
            events => $"RunScheduled count: {events.Length}");
        var firstRun = Assert.Single(firstScheduled);

        var failures = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunFailed>()
                .Where(e => e.RunId == firstRun.RunId).ToArray(),
            events => events.Length == 1,
            "Run Worker to report the container provisioning exception",
            events => $"RunFailed count: {events.Length}");
        Assert.Contains("provisioning failed: simulated create failure", Assert.Single(failures).Cause);
        Assert.DoesNotContain(await _fx.AppendedAsync(),
            e => e is RunProcessing processing && processing.RunId == firstRun.RunId);
        Assert.Empty(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Orchestrator to retry the provisioning failure",
            events => $"RunScheduled count: {events.Length}");

        var retry = scheduled[1];
        Assert.Equal(firstRun.TaskId, retry.TaskId);
        Assert.NotEqual(firstRun.RunId, retry.RunId);
        Assert.NotEqual(firstRun.Input.SessionId, retry.Input.SessionId);
        await WaitForRunProcessingAsync(retry);

        await log.AppendAsync(CompletedCallback(retry, "workflow-provisioning-retry-completed"),
            CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunCompleted>()
                .Where(e => e.RunId == retry.RunId).ToArray(),
            events => events.Length == 1,
            "Run Worker to complete the successfully provisioned retry",
            events => $"RunCompleted count: {events.Length}");

        var previous = await ReadStateAsync(state, firstRun.RunId!.Value);
        var current = await EventuallyAsync(
            () => ReadStateAsync(state, retry.RunId!.Value),
            value => value.Run.Status == RunStatuses.Succeeded
                && value.Task.Status == TaskStatuses.Succeeded,
            "Orchestrator to settle the retried Run and Task",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");

        Assert.Equal(RunStatuses.Failed, previous.Run.Status);
        Assert.Equal(RunStatuses.Succeeded, current.Run.Status);
        Assert.Equal(TaskStatuses.Succeeded, current.Task.Status);
        Assert.Equal(2, _provisioner.Plans.Count);
        Assert.Single(_provisioner.StoppedContainers);
    }

    [Fact]
    public async Task Container_start_failure_fails_the_run_and_the_orchestrator_retries_successfully()
    {
        const long itemNumber = 210;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        _provisioner.StartReturnsRunning = false;

        await log.AppendAsync(Command(itemNumber), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Orchestrator to schedule the initial Run",
            events => $"RunScheduled count: {events.Length}");
        var firstRun = Assert.Single(scheduled);

        var failures = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunFailed>()
                .Where(e => e.RunId == firstRun.RunId).ToArray(),
            events => events.Length == 1,
            "Run Worker to report that the container did not reach running",
            events => $"RunFailed count: {events.Length}");
        Assert.Contains("container pi-session-", Assert.Single(failures).Cause);
        Assert.DoesNotContain(await _fx.AppendedAsync(),
            e => e is RunProcessing processing && processing.RunId == firstRun.RunId);
        Assert.Empty(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());

        _provisioner.StartReturnsRunning = true;

        scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Orchestrator to retry the failed container start",
            events => $"RunScheduled count: {events.Length}");

        var retry = scheduled[1];
        Assert.Equal(firstRun.TaskId, retry.TaskId);
        Assert.NotEqual(firstRun.RunId, retry.RunId);
        Assert.NotEqual(firstRun.Input.SessionId, retry.Input.SessionId);
        await WaitForRunProcessingAsync(retry);

        await log.AppendAsync(CompletedCallback(retry, "workflow-container-start-retry-completed"),
            CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunCompleted>()
                .Where(e => e.RunId == retry.RunId).ToArray(),
            events => events.Length == 1,
            "Run Worker to complete the successfully started retry",
            events => $"RunCompleted count: {events.Length}");

        var previous = await ReadStateAsync(state, firstRun.RunId!.Value);
        var current = await EventuallyAsync(
            () => ReadStateAsync(state, retry.RunId!.Value),
            value => value.Run.Status == RunStatuses.Succeeded
                && value.Task.Status == TaskStatuses.Succeeded,
            "Orchestrator to settle the retried Run and Task",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");

        Assert.Equal(RunStatuses.Failed, previous.Run.Status);
        Assert.Equal(RunStatuses.Succeeded, current.Run.Status);
        Assert.Equal(TaskStatuses.Succeeded, current.Task.Status);
        Assert.Equal(2, _provisioner.Plans.Count);
    }

    [Fact]
    public async Task A_failed_run_retries_with_a_fresh_session_and_the_retry_can_complete()
    {
        const long itemNumber = 202;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var firstRun = await StartPlanRunAsync(itemNumber);

        await log.AppendAsync(FailedCallback(firstRun, "workflow-retry-failure-1"), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Orchestrator to schedule one retry",
            events => $"RunScheduled count for item {itemNumber}: {events.Length}");

        var retry = scheduled[1];
        Assert.Equal(firstRun.TaskId, retry.TaskId);
        Assert.NotEqual(firstRun.RunId, retry.RunId);
        Assert.NotEqual(firstRun.Input.SessionId, retry.Input.SessionId);
        Assert.Null(retry.Input.ResumeRunId);
        await WaitForRunProcessingAsync(retry);

        await log.AppendAsync(CompletedCallback(retry, "workflow-retry-completed-2"), CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunCompleted>()
                .Where(e => e.RunId == retry.RunId).ToArray(),
            events => events.Length == 1,
            "Run Worker to complete the retry",
            events => $"RunCompleted count for retry: {events.Length}");

        var firstState = await EventuallyAsync(
            () => ReadStateAsync(state, firstRun.RunId!.Value),
            value => value.Run.Status == RunStatuses.Failed,
            "Orchestrator to persist the first Run failure",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");
        var retryState = await EventuallyAsync(
            () => ReadStateAsync(state, retry.RunId!.Value),
            value => value.Run.Status == RunStatuses.Succeeded
                && value.Task.Status == TaskStatuses.Succeeded,
            "Orchestrator to complete the retried Task",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");

        Assert.Equal(firstRun.TaskId, retry.TaskId);
        Assert.Equal(TaskTypes.Plan, firstState.Task.Type);
        Assert.Equal(WorkflowStatuses.Active, retryState.Workflow.Status);
        Assert.Equal(2, _provisioner.Plans.Count);
    }

    [Fact]
    public async Task A_run_failure_retry_limit_parks_the_task_without_scheduling_another_run()
    {
        const long itemNumber = 203;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var runs = new List<RunScheduled> { await StartPlanRunAsync(itemNumber) };

        // MaxRunRetries defaults to 2: the initial Run plus two retries, then park.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var current = runs[attempt - 1];
            await log.AppendAsync(
                FailedCallback(current, $"workflow-retry-limit-failure-{attempt}"),
                CancellationToken.None);

            if (attempt < 3)
            {
                var expectedCount = attempt + 1;
                var scheduled = await EventuallyAsync(
                    async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                        .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
                    events => events.Length == expectedCount,
                    $"Orchestrator to schedule retry {attempt}",
                    events => $"RunScheduled count for item {itemNumber}: {events.Length}");
                runs = scheduled.ToList();
                await WaitForRunProcessingAsync(runs[^1]);
            }
        }

        var finalRun = runs[^1];
        var finalState = await EventuallyAsync(
            () => ReadStateAsync(state, finalRun.RunId!.Value),
            value => value.Run.Status == RunStatuses.Failed
                && value.Task.Status == TaskStatuses.WaitingForHuman,
            "Orchestrator to park the Task after exhausting retries",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");

        var scheduledRuns = (await _fx.AppendedAsync()).OfType<RunScheduled>()
            .Count(e => e.Input.ItemNumber == itemNumber);
        Assert.Equal(3, scheduledRuns);
        Assert.Equal(3, await FailedRunCountAsync(state, finalRun.TaskId!.Value));
        Assert.Equal(TaskStatuses.WaitingForHuman, finalState.Task.Status);
    }

    private async Task<RunScheduled> StartPlanRunAsync(long itemNumber)
    {
        var log = _host!.Services.GetRequiredService<IEventLog>();
        await log.AppendAsync(Command(itemNumber), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            $"Orchestrator to schedule a Run for item {itemNumber}",
            events => $"RunScheduled count: {events.Length}");

        var run = Assert.Single(scheduled);
        await WaitForRunProcessingAsync(run);
        return run;
    }

    [Fact]
    public async Task Review_and_fix_flow_completes_multiple_successful_iterations_before_testing()
    {
        const long itemNumber = 212;
        const string agentBranch = "agent/review-rounds-212";
        _host!.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<OrchestrationOptions>>()
            .Value.MaxReviewRounds = 3;
        var log = _host.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        await log.AppendAsync(Command(itemNumber) with
        {
            Command = "/code",
            Text = "/code",
        }, CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Orchestrator to schedule the initial Implement Run",
            events => $"RunScheduled count: {events.Length}");
        var implementRun = Assert.Single(scheduled);
        await WaitForRunProcessingAsync(implementRun);

        async Task<RunScheduled> CompleteImplementAndGetReviewAsync(
            RunScheduled current, int iteration)
        {
            await log.AppendAsync(
                CompletedCallback(current, $"review-rounds-implement-{iteration}",
                    agentBranch, $"review-rounds-head-{iteration}"),
                CancellationToken.None);

            await EventuallyAsync(
                async () => (await _fx.AppendedAsync()).OfType<PublishPr>()
                    .Count(e => e.ItemNumber == itemNumber),
                count => count == iteration,
                $"Orchestrator to publish PR update for implementation round {iteration}",
                count => $"PublishPr count: {count}");

            await EventuallyAsync(
                async () => (await _fx.AppendedAsync()).OfType<PrPublished>()
                    .Count(e => e.ItemNumber == itemNumber),
                count => count == iteration,
                $"Publisher to confirm PR update for implementation round {iteration}",
                count => $"PrPublished count: {count}");

            var next = await EventuallyAsync(
                async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                    .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
                events => events.Length == iteration * 2,
                $"Orchestrator to schedule Review round {iteration + 1}",
                events => $"RunScheduled count: {events.Length}");
            var review = next[^1];
            Assert.Equal("reviewer", review.Input.Profile);
            await WaitForRunProcessingAsync(review);
            return review;
        }

        var reviewRun = await CompleteImplementAndGetReviewAsync(implementRun, 1);

        for (var round = 1; round <= 2; round++)
        {
            await log.AppendAsync(new ReviewCommentsSubmitted
            {
                Owner = "workflow-tests",
                Repo = "fixture",
                ItemNumber = itemNumber,
                PrNumber = 456,
                WorkflowId = reviewRun.WorkflowId,
                TaskId = reviewRun.TaskId,
                RunId = reviewRun.RunId,
                Comments =
                [
                    new ReviewFinding("src/App.cs", 40 + round, "high",
                        $"Fix required in review round {round}."),
                ],
            }, CancellationToken.None);
            await log.AppendAsync(
                CompletedCallback(reviewRun, $"review-rounds-review-{round}"),
                CancellationToken.None);

            var afterFix = await EventuallyAsync(
                async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                    .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
                events => events.Length == round * 2 + 1,
                $"Orchestrator to schedule Implement after review round {round}",
                events => $"RunScheduled count: {events.Length}");

            await EventuallyAsync(
                async () => (await _fx.AppendedAsync()).OfType<PublishReview>()
                    .Count(e => e.PrNumber == 456),
                count => count == round,
                $"Orchestrator to publish REQUEST_CHANGES for review round {round}",
                count => $"PublishReview count: {count}");

            var nextImplement = afterFix[^1];
            Assert.Equal("coder", nextImplement.Input.Profile);
            await WaitForRunProcessingAsync(nextImplement);
            reviewRun = await CompleteImplementAndGetReviewAsync(nextImplement, round + 1);
        }

        await log.AppendAsync(
            CompletedCallback(reviewRun, "review-rounds-final-review-approved"),
            CancellationToken.None);

        var finalScheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 7,
            "Orchestrator to schedule TestDesign after the final clean review",
            events => $"RunScheduled count: {events.Length}");
        Assert.Equal("testing", finalScheduled[^1].Input.Profile);

        var verdicts = (await _fx.AppendedAsync()).OfType<PublishReview>()
            .Where(e => e.PrNumber == 456).ToArray();
        Assert.Equal(3, verdicts.Length);
        Assert.Equal(new[] { "REQUEST_CHANGES", "REQUEST_CHANGES", "APPROVE" },
            verdicts.Select(e => e.Verdict).ToArray());

        var finalState = await ReadStateAsync(state, reviewRun.RunId!.Value);
        Assert.Equal(2, finalState.Workflow.ReviewRounds);
        Assert.Equal(TaskStatuses.Succeeded, finalState.Task.Status);
        Assert.Equal(TaskTypes.TestDesign,
            (await ReadStateAsync(state, finalScheduled[^1].RunId!.Value)).Task.Type);
        Assert.Equal(3, _github.PullRequests.Count);
        await EventuallyAsync(
            () => Task.FromResult(_github.Reviews.Count),
            count => count == 3,
            "Publisher to submit all three review verdicts",
            count => $"GitHub review calls: {count}");
    }

    private async Task WaitForRunProcessingAsync(RunScheduled run)
    {
        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunProcessing>()
                .Count(e => e.RunId == run.RunId),
            count => count == 1,
            $"Run Worker to provision Run {run.RunId}",
            count => $"RunProcessing count: {count}");
    }

    private async Task<int> FailedRunCountAsync(IOrchestrationState state, long taskId)
    {
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        return (await state.ListRunsAsync(
            taskId, RunStatuses.Failed, uow, CancellationToken.None)).Count;
    }

    private static AgentCallback FailedCallback(RunScheduled run, string eventId) => new()
    {
        RunId = run.RunId,
        TaskId = run.TaskId,
        WorkflowId = run.WorkflowId,
        Route = "failed",
        EventId = eventId,
        Body = JsonSerializer.Serialize(new
        {
            sessionId = run.Input.SessionId,
            error = "Simulated agent failure without report_completion.",
        }),
    };

    private static AgentCallback CompletedCallback(
        RunScheduled run, string eventId, string? branch = null, string? commitSha = null) => new()
    {
        RunId = run.RunId,
        TaskId = run.TaskId,
        WorkflowId = run.WorkflowId,
        Route = "completed",
        EventId = eventId,
        Body = JsonSerializer.Serialize(new
        {
            sessionId = run.Input.SessionId,
            result = new { branch, commitSha },
        }),
    };

    [Fact]
    public async Task A_callback_with_a_mismatched_session_is_ignored_while_the_run_is_active()
    {
        const long itemNumber = 206;
        const string eventId = "workflow-mismatched-session-callback";
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var run = await StartPlanRunAsync(itemNumber);
        var runId = run.RunId!.Value;

        await log.AppendAsync(new AgentCallback
        {
            RunId = run.RunId,
            TaskId = run.TaskId,
            WorkflowId = run.WorkflowId,
            Route = "completed",
            EventId = eventId,
            Body = JsonSerializer.Serialize(new
            {
                sessionId = "a-different-session",
                result = new { branch = "agent/stale", commitSha = "deadbeef" },
            }),
        }, CancellationToken.None);

        await EventuallyAsync(
            () => IsCallbackProcessedAsync(runId, eventId),
            processed => processed,
            "Run Worker to acknowledge the callback from a different session",
            processed => $"callback processed: {processed}");

        var current = await ReadStateAsync(state, runId);
        Assert.Equal(RunStatuses.Processing, current.Run.Status);
        Assert.Equal(TaskStatuses.Processing, current.Task.Status);
        Assert.Contains(
            await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync(),
            entry => entry.RunId == runId);
        Assert.DoesNotContain(await _fx.AppendedAsync(),
            e => e is RunCompleted completed && completed.RunId == runId);
        Assert.DoesNotContain(await _fx.AppendedAsync(),
            e => e is RunFailed failed && failed.RunId == runId);
    }

    [Fact]
    public async Task Multiple_terminal_callbacks_for_one_run_settle_it_only_once()
    {
        const long itemNumber = 207;
        const string firstEventId = "workflow-terminal-callback-first";
        const string secondEventId = "workflow-terminal-callback-second";
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var run = await StartPlanRunAsync(itemNumber);
        var runId = run.RunId!.Value;

        await log.AppendAsync(CompletedCallback(run, firstEventId), CancellationToken.None);
        await log.AppendAsync(CompletedCallback(run, secondEventId), CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunCompleted>()
                .Count(e => e.RunId == runId),
            count => count == 1,
            "Run Worker to settle the terminal callbacks exactly once",
            count => $"RunCompleted count: {count}");

        await EventuallyAsync(
            async () => await IsCallbackProcessedAsync(runId, firstEventId)
                && await IsCallbackProcessedAsync(runId, secondEventId),
            processed => processed,
            "Run Worker to acknowledge both terminal callback records",
            processed => $"both callbacks processed: {processed}");

        var current = await EventuallyAsync(
            () => ReadStateAsync(state, runId),
            value => value.Run.Status == RunStatuses.Succeeded
                && value.Task.Status == TaskStatuses.Succeeded,
            "Orchestrator to process the single RunCompleted event",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");
        Assert.Empty(await _host.Services.GetRequiredService<RunRegistryStore>()
            .LoadUnfinishedAsync());
        Assert.Single(await _fx.AppendedAsync(),
            e => e is RunCompleted completed && completed.RunId == runId);
    }

    [Fact]
    public async Task Escalation_parks_the_task_and_resume_starts_a_fresh_run_without_accepting_a_stale_callback()
    {
        const long itemNumber = 204;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var firstRun = await StartPlanRunAsync(itemNumber);

        await log.AppendAsync(new AgentCallback
        {
            RunId = firstRun.RunId,
            TaskId = firstRun.TaskId,
            WorkflowId = firstRun.WorkflowId,
            Route = "tool",
            EventId = "workflow-escalation-tool-call",
            Body = JsonSerializer.Serialize(new
            {
                sessionId = firstRun.Input.SessionId,
                eventId = "workflow-escalation-tool-call",
                toolName = "report_blocker",
                args = new
                {
                    description = "The agent needs a human decision",
                    cause = "The required environment is unavailable",
                    options = new[] { "Restore the environment", "Change the approach" },
                },
            }),
        }, CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunStopRequested>()
                .Where(e => e.RunId == firstRun.RunId).ToArray(),
            events => events.Length == 1,
            "Orchestrator to request stopping the escalated Run",
            events => $"RunStopRequested count: {events.Length}");

        var parked = await EventuallyAsync(
            () => ReadStateAsync(state, firstRun.RunId!.Value),
            value => value.Run.Status == RunStatuses.Cancelled
                && value.Task.Status == TaskStatuses.WaitingForHuman,
            "Run Worker and Orchestrator to stop and park the escalated Run",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");

        Assert.Equal(TaskTypes.Plan, parked.Task.Type);
        Assert.Single(_provisioner.StoppedContainers);

        await log.AppendAsync(Command(itemNumber) with
        {
            Command = "/resume",
            Text = "/resume",
            CommentId = itemNumber + 1000,
        }, CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Orchestrator to resume the parked Task with a new Run",
            events => $"RunScheduled count: {events.Length}");

        var resumedRun = scheduled[1];
        Assert.Equal(firstRun.TaskId, resumedRun.TaskId);
        Assert.NotEqual(firstRun.RunId, resumedRun.RunId);
        Assert.NotEqual(firstRun.Input.SessionId, resumedRun.Input.SessionId);
        Assert.Null(resumedRun.Input.ResumeRunId);
        await WaitForRunProcessingAsync(resumedRun);

        // A terminal callback from the previous Run can arrive after /resume. The old
        // registry row is finished, so the Run Worker must acknowledge and ignore it.
        const string staleEventId = "workflow-escalation-stale-terminal";
        await log.AppendAsync(CompletedCallback(firstRun, staleEventId), CancellationToken.None);

        await EventuallyAsync(
            () => IsCallbackProcessedAsync(firstRun.RunId!.Value, staleEventId),
            processed => processed,
            "Run Worker to acknowledge the stale terminal callback",
            processed => $"callback processed: {processed}");

        var current = await ReadStateAsync(state, resumedRun.RunId!.Value);
        Assert.Equal(RunStatuses.Processing, current.Run.Status);
        Assert.Equal(TaskStatuses.Processing, current.Task.Status);

        var previous = await ReadStateAsync(state, firstRun.RunId!.Value);
        Assert.Equal(RunStatuses.Cancelled, previous.Run.Status);
        Assert.Equal(resumedRun.TaskId, previous.Task.Id);
        Assert.DoesNotContain(await _fx.AppendedAsync(),
            e => e is RunCompleted { RunId: var runId } && runId == firstRun.RunId);
    }

    private async Task<bool> IsCallbackProcessedAsync(long runId, string eventId)
    {
        await using var command = _fx.DataSource.CreateCommand("""
            SELECT EXISTS (
                SELECT 1
                FROM events
                WHERE type = 'AgentCallback'
                  AND run_id = @run
                  AND payload->>'eventId' = @event
                  AND processed_at IS NOT NULL
            )
            """);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("event", eventId);
        return (bool)(await command.ExecuteScalarAsync())!;
    }

    private async Task<int> ProcessedPublicationCountAsync(string type, string idempotencyKey)
    {
        await using var command = _fx.DataSource.CreateCommand("""
            SELECT COUNT(*)
            FROM events
            WHERE type = @type
              AND payload->>'idempotencyKey' = @key
              AND processed_at IS NOT NULL
            """);
        command.Parameters.AddWithValue("type", type);
        command.Parameters.AddWithValue("key", idempotencyKey);
        return (int)(long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<int> ProcessedPublishCommentCountAsync()
    {
        await using var command = _fx.DataSource.CreateCommand(
            "SELECT COUNT(*) FROM events WHERE type = 'PublishComment' AND processed_at IS NOT NULL");
        return (int)(long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<(WorkflowRow Workflow, TaskRow Task, RunRow Run)> ReadStateAsync(
        IOrchestrationState state, long runId)
    {
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var run = await state.GetRunAsync(runId, uow, CancellationToken.None);
        var task = await state.GetTaskAsync(run.TaskId, uow, CancellationToken.None);
        var workflow = await state.GetWorkflowAsync(task.WorkflowId, uow, CancellationToken.None);
        return (workflow, task, run);
    }

    private async Task<WorkflowRow> ReadWorkflowAsync(IOrchestrationState state, long workflowId)
    {
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        return await state.GetWorkflowAsync(workflowId, uow, CancellationToken.None);
    }

    private static UserCommand Command(long itemNumber) => new()
    {
        Owner = "workflow-tests",
        Repo = "fixture",
        ItemNumber = itemNumber,
        Command = "/plan",
        CommentId = itemNumber,
        Author = "tester",
        AuthorPermission = "write",
        Text = "/plan",
    };

    private static async Task<T> EventuallyAsync<T>(
        Func<Task<T>> read,
        Func<T, bool> predicate,
        string description,
        Func<T, string> format)
    {
        var stopwatch = Stopwatch.StartNew();
        var last = default(T)!;

        do
        {
            last = await read();
            if (predicate(last))
                return last;

            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
        while (stopwatch.Elapsed < WaitTimeout);

        throw new TimeoutException(
            $"Timed out waiting for {description} after {WaitTimeout}. Last observation: {format(last)}");
    }

    private sealed class RecordingGithubWriteApi : IGithubWriteApi
    {
        public ConcurrentQueue<PublishComment> Comments { get; } = new();
        public ConcurrentQueue<PublishPr> PullRequests { get; } = new();
        public ConcurrentQueue<PublishReview> Reviews { get; } = new();

        public Task<long> CreateCommentAsync(PublishComment evt, CancellationToken ct)
        {
            Comments.Enqueue(evt);
            return Task.FromResult(123L);
        }

        public Task<long> CreateOrUpdatePrAsync(PublishPr evt, CancellationToken ct)
        {
            PullRequests.Enqueue(evt);
            return Task.FromResult(456L);
        }

        public Task<long> SubmitReviewAsync(PublishReview evt, CancellationToken ct)
        {
            Reviews.Enqueue(evt);
            return Task.FromResult(789L);
        }

        public Task MoveBoardItemAsync(PublishBoardMove evt, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class RecordingProvisioner : IContainerProvisioner
    {
        public ConcurrentQueue<ContainerPlan> Plans { get; } = new();
        public ConcurrentQueue<string> StoppedContainers { get; } = new();
        public bool ImageExists { get; set; } = true;
        public Exception? CreateContainerException { get; set; }
        public bool StartReturnsRunning { get; set; } = true;

        public Task<bool> ImageExistsAsync(string image, CancellationToken cancellationToken) =>
            Task.FromResult(ImageExists);

        public Task<string?> CreateContainerAsync(ContainerPlan plan, CancellationToken cancellationToken)
        {
            Plans.Enqueue(plan);
            if (CreateContainerException is { } exception)
            {
                CreateContainerException = null;
                throw exception;
            }

            return Task.FromResult<string?>("fake-container-" + plan.Name);
        }

        public Task<bool> StartAndWaitRunningAsync(
            string container, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(StartReturnsRunning);

        public Task<ContainerSnapshot> GetContainerStateAsync(
            string container, CancellationToken cancellationToken) =>
            Task.FromResult(new ContainerSnapshot("running", null, null));

        public Task<bool> StopAsync(string container, CancellationToken cancellationToken)
        {
            StoppedContainers.Enqueue(container);
            return Task.FromResult(true);
        }

        public Task<bool> RemoveAsync(string container, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }
}
