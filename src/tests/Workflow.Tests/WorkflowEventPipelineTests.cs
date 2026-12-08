using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using PiAgent.Platform.Config;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Orchestration;
using PiAgent.Orchestration.Consumers;
using PiAgent.Orchestration.State;
using PiAgent.Persistence;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Workflow.Tests;

/// <summary>
/// Exercises the real EventLog consumer loop and Orchestrator against PostgreSQL.
/// These tests deliberately stop at run_scheduled: Run Worker execution is added by
/// the next integration-test layer, without replacing the Orchestrator or its consumers.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowEventPipelineTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);
    private readonly PostgresFixture _fx;
    private readonly string _configRoot = Path.Combine(
        Path.GetTempPath(), "pi-agent-workflow-event-tests", Guid.NewGuid().ToString("N"));
    private IHost? _host;

    public WorkflowEventPipelineTests(PostgresFixture fx)
    {
        _fx = fx;
    }

    public async Task InitializeAsync()
    {
        await _fx.ResetAsync();

        // the EventLog delivery tuning and the Orchestrator group come from the fixture
        // settings file (ADR-0011) — the production shape the pipeline asserts
        Directory.CreateDirectory(_configRoot);
        await File.WriteAllTextAsync(Path.Combine(_configRoot, "settings.json"), """
            {
              "EventLog": {
                "PollIntervalSeconds": 1,
                "VisibilityTimeoutSeconds": 30,
                "MaxAttempts": 3,
                "Batch": 10
              },
              "Orchestrator": {
                "MinCommandPermission": "write",
                "WorkerProfile": "azh-worker",
                "MaxRunRetries": 2,
                "DefaultBranchFallback": "main",
                "ProfileSecrets": { "azh-worker": ["github-write-pat.txt", "auth.json"], "stub": [] },
                "StatusLabels": ["grilling", "writing-spec", "implementing", "verifying", "delivered"],
                "AwaitingUserLabel": "awaiting-user",
                "ProfileResumeSession": { "azh-worker": true }
              }
            }
            """);

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["Workers:Orchestrator:Enabled"] = "true",
            ["Workers:Publisher:Enabled"] = "false",
            ["Workers:GithubSync:Enabled"] = "false",
            ["Workers:RunWorker:Enabled"] = "false",
            ["PI_AGENT_CONFIG_DIR"] = _configRoot,
        };

        _host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureAppConfiguration((_, configuration) =>
                configuration.AddSettingsFile(_configRoot).AddInMemoryCollection(settings))
            .ConfigureServices((context, services) =>
            {
                services.AddEventLog(context.Configuration);
                WorkflowTestServices.UseSharedEventLog(services, _fx);
                services.AddPiPersistence(context.Configuration);
                services.AddOrchestrator(context.Configuration);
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

        if (Directory.Exists(_configRoot))
            Directory.Delete(_configRoot, recursive: true);
    }

    [Fact]
    public async Task User_command_flows_through_the_real_consumer_loop_and_schedules_one_run()
    {
        const long itemNumber = 101;
        var log = _host!.Services.GetRequiredService<IEventLog>();

        await log.AppendAsync(Command(itemNumber, commentId: 1), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 1,
            "one RunScheduled event",
            events => $"RunScheduled count: {events.Length}",
            WaitTimeout);

        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);

        var workflow = await state.FindWorkflowAsync(
            new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None);

        Assert.NotNull(workflow);
        Assert.Equal(WorkflowStatuses.Working, workflow.Status);

        var run = Assert.Single(await state.ListRunsAsync(
            workflow.Id, uow, CancellationToken.None));
        Assert.Equal(RunStatuses.Scheduled, run.Status);
        Assert.Equal("azh-worker", run.Input.Profile);

        Assert.Equal(workflow.Id, scheduled[0].WorkflowId);
        Assert.Equal(run.Id, scheduled[0].RunId);
    }

    [Fact]
    public async Task A_second_command_for_an_active_workflow_does_not_schedule_another_run()
    {
        const long itemNumber = 102;
        var log = _host!.Services.GetRequiredService<IEventLog>();

        await log.AppendAsync(Command(itemNumber, commentId: 1), CancellationToken.None);
        await log.AppendAsync(Command(itemNumber, commentId: 2), CancellationToken.None);

        await EventuallyAsync(
            ProcessedUserCommandCountAsync,
            count => count == 2,
            "both UserCommand events to be acknowledged",
            count => $"processed UserCommand count: {count}",
            WaitTimeout);

        var appended = await _fx.AppendedAsync();
        Assert.Single(appended.OfType<RunScheduled>());

        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);

        var workflow = await state.FindWorkflowAsync(
            new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None);

        Assert.NotNull(workflow);
        Assert.Equal(WorkflowStatuses.Working, workflow.Status);
        Assert.Single(await state.ListRunsAsync(workflow.Id, uow, CancellationToken.None));
    }

    [Fact]
    public async Task Concurrent_commands_for_one_workflow_create_only_one_active_run()
    {
        const long itemNumber = 103;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var orchestrator = _host.Services.GetRequiredService<Orchestrator>();
        using var secondHost = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddSingleton<IEventQueue>(_fx.Log);
                services.AddSingleton<IOptionsMonitor<EventLogOptions>>(new FixedOptionsMonitor(new EventLogOptions
                {
                    PollIntervalSeconds = 1,
                    VisibilityTimeoutSeconds = 30,
                    MaxAttempts = 3,
                    Batch = 1,
                }));
                services.AddSingleton(new OrchestratorInbound(orchestrator));
                services.AddHostedService<EventConsumerRunner<OrchestratorInbound>>();
            })
            .Build();

        await secondHost.StartAsync();
        await log.AppendAsync(Command(itemNumber, commentId: 1), CancellationToken.None);
        await log.AppendAsync(Command(itemNumber, commentId: 2), CancellationToken.None);

        await EventuallyAsync(
            ProcessedUserCommandCountAsync,
            count => count == 2,
            "both instances to acknowledge the two commands in the same stream",
            count => $"processed UserCommand count: {count}",
            WaitTimeout);
        await secondHost.StopAsync();

        var appended = await _fx.AppendedAsync();
        var scheduled = Assert.Single(appended.OfType<RunScheduled>());
        Assert.Equal(itemNumber, scheduled.Input.ItemNumber);

        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var workflow = await state.FindWorkflowAsync(
            new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None);

        Assert.NotNull(workflow);
        Assert.Single(await state.ListRunsAsync(workflow.Id, uow, CancellationToken.None));
        Assert.NotNull(await state.GetActiveRunAsync(workflow.Id, uow, CancellationToken.None));
    }

    [Fact]
    public async Task Item_closure_through_the_real_consumer_loop_closes_the_workflow_and_stops_the_run()
    {
        const long itemNumber = 104;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        await log.AppendAsync(Command(itemNumber, commentId: 1), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 1,
            "one RunScheduled event",
            events => $"RunScheduled count: {events.Length}",
            WaitTimeout);
        var runId = Assert.Single(scheduled).RunId!.Value;

        await log.AppendAsync(new ItemClosed
        {
            Owner = "workflow-tests",
            Repo = "fixture",
            Number = itemNumber,
        }, CancellationToken.None);

        var workflow = await EventuallyAsync(
            async () =>
            {
                await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
                var run = await state.GetRunAsync(runId, uow, CancellationToken.None);
                return await state.GetWorkflowAsync(run.WorkflowId, uow, CancellationToken.None);
            },
            workflow => workflow.Status == WorkflowStatuses.Closed,
            "Orchestrator to close the Workflow on ItemClosed",
            workflow => $"Workflow status: {workflow.Status}",
            WaitTimeout);

        Assert.Equal(WorkflowStatuses.Closed, workflow.Status);
        // the queued run (never claimed — no consumer runs the run_scheduled here) settles
        // by the Orchestrator's cancel-pending path, not a stop request (ADR-0010
        // amendment #106): the pending delivery is cancelled, the run row cancelled, and
        // no RunStopRequested is appended
        Assert.DoesNotContain(await _fx.AppendedAsync(), e => e is RunStopRequested);
        Assert.Equal("cancelled", (await ReadRunAsync(state, runId)).Status);
    }

    private static async Task<RunRow> ReadRunAsync(IOrchestrationState state, long runId)
    {
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        return await state.GetRunAsync(runId, uow, CancellationToken.None);
    }

    private async Task<int> ProcessedUserCommandCountAsync()
    {
        return await ProcessedEventCountAsync("UserCommand");
    }

    private async Task<int> ProcessedEventCountAsync(string type)
    {
        await using var command = _fx.DataSource.CreateCommand(
            $"SELECT COUNT(*) FROM events WHERE type = '{type}' AND processed_at IS NOT NULL");
        return (int)(long)(await command.ExecuteScalarAsync())!;
    }

    // ---- review wake (T5): the real consumer loop, both branches ----------------------

    [Fact]
    public async Task A_review_on_the_linked_pr_of_an_idle_delivered_workflow_wakes_the_worker()
    {
        const long itemNumber = 201;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        await log.AppendAsync(Command(itemNumber, commentId: 1), CancellationToken.None);
        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 1,
            "one RunScheduled event",
            events => $"RunScheduled count: {events.Length}",
            WaitTimeout);

        // the run delivers: the agent reported its PR (run 1's pr_reported event), run
        // completion records the head PR and flips delivered
        await log.AppendAsync(new PrCreationReported
        {
            Owner = "workflow-tests", Repo = "fixture", ItemNumber = itemNumber,
            RunId = Assert.Single(scheduled).RunId, PrUrl = "https://github.com/workflow-tests/fixture/pull/28",
        }, CancellationToken.None);
        await log.AppendAsync(new RunCompleted
        {
            Owner = "workflow-tests", Repo = "fixture", ItemNumber = itemNumber,
            RunId = Assert.Single(scheduled).RunId, Branch = "ai/1", CommitSha = "c0ffee",
        }, CancellationToken.None);
        // the runs and agent consumers race on the issue stream: the delivery may only land
        // after the run's git facts are recorded (a late completion delivers nothing), so
        // the test waits for the pinned revision first
        await EventuallyAsync(
            async () =>
            {
                await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
                var workflow = (await state.FindWorkflowAsync(
                    new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None))!;
                return workflow.HeadSha;
            },
            headSha => headSha == "c0ffee",
            "the completed run's git facts to be recorded",
            headSha => $"head sha: {headSha}",
            WaitTimeout);
        await EventuallyAsync(
            async () =>
            {
                await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
                var workflow = (await state.FindWorkflowAsync(
                    new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None))!;
                return workflow.Status;
            },
            status => status == WorkflowStatuses.Delivered,
            "the Workflow to become delivered",
            status => $"status: {status}",
            WaitTimeout);

        // a review on the linked PR arrives while the worker is idle → one new Run
        await log.AppendAsync(new ReviewAdded
        {
            Owner = "workflow-tests", Repo = "fixture", PrNumber = 28,
            ReviewId = 900, Author = "reviewer", Verdict = "CHANGES_REQUESTED",
            Body = "fix the naming", EventId = "review:900",
        }, CancellationToken.None);

        var wakes = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 2,
            "the review wake to schedule a second Run",
            events => $"RunScheduled count: {events.Length}",
            WaitTimeout);

        var woken = wakes[1];
        Assert.Equal(28, woken.Input.PrNumber); // the linked PR
        Assert.Equal("c0ffee", woken.Input.ReviewHeadSha); // the pinned revision
        Assert.Equal("ai/1", woken.Input.AgentBranch); // the resumed branch
        Assert.Equal(itemNumber, woken.Input.ItemNumber);
        Assert.Contains("fix the naming", woken.Input.Command);

        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var workflow = await state.FindWorkflowAsync(
            new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None);
        Assert.Equal(WorkflowStatuses.Working, workflow!.Status);
    }

    [Fact]
    public async Task A_review_while_a_run_is_active_and_a_redelivered_review_schedule_nothing()
    {
        const long itemNumber = 202;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        await log.AppendAsync(Command(itemNumber, commentId: 1), CancellationToken.None);
        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 1,
            "one RunScheduled event",
            events => $"RunScheduled count: {events.Length}",
            WaitTimeout);
        // the agent reported its PR (run 1's pr_reported event); run completion delivers
        await log.AppendAsync(new PrCreationReported
        {
            Owner = "workflow-tests", Repo = "fixture", ItemNumber = itemNumber,
            RunId = 1, PrUrl = "https://github.com/workflow-tests/fixture/pull/28",
        }, CancellationToken.None);
        await log.AppendAsync(new RunCompleted
        {
            Owner = "workflow-tests", Repo = "fixture", ItemNumber = itemNumber,
            RunId = 1, Branch = "ai/1", CommitSha = "c0ffee",
        }, CancellationToken.None);
        await EventuallyAsync(
            async () =>
            {
                await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
                var workflow = (await state.FindWorkflowAsync(
                    new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None))!;
                return workflow.HeadSha;
            },
            headSha => headSha == "c0ffee",
            "the completed run's git facts to be recorded",
            headSha => $"head sha: {headSha}",
            WaitTimeout);
        // the delivery rides the issue stream, the review the PR stream: the review
        // may only land once the workflow's linked PR is recorded
        await EventuallyAsync(
            async () =>
            {
                await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
                var workflow = (await state.FindWorkflowAsync(
                    new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None))!;
                return workflow.Status;
            },
            status => status == WorkflowStatuses.Delivered,
            "the Workflow to become delivered",
            status => $"status: {status}",
            WaitTimeout);

        // the first review wakes the idle worker
        await log.AppendAsync(new ReviewAdded
        {
            Owner = "workflow-tests", Repo = "fixture", PrNumber = 28,
            ReviewId = 900, Author = "reviewer", Verdict = "CHANGES_REQUESTED",
            Body = "fix the naming", EventId = "review:900",
        }, CancellationToken.None);
        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>().ToArray(),
            events => events.Length == 2,
            "the wake run",
            events => $"RunScheduled count: {events.Length}",
            WaitTimeout);
        await EventuallyAsync(
            () => ProcessedEventCountAsync("ReviewAdded"),
            count => count >= 1,
            "the wake review to be acknowledged",
            count => $"processed ReviewAdded count: {count}",
            WaitTimeout);

        // the SAME review redelivered — the log's (type, eventId) dedup absorbs it
        await log.AppendAsync(new ReviewAdded
        {
            Owner = "workflow-tests", Repo = "fixture", PrNumber = 28,
            ReviewId = 900, Author = "reviewer", Verdict = "CHANGES_REQUESTED",
            Body = "fix the naming", EventId = "review:900",
        }, CancellationToken.None);
        // a later review lands while that Run is active — ignored
        await log.AppendAsync(new ReviewAdded
        {
            Owner = "workflow-tests", Repo = "fixture", PrNumber = 28,
            ReviewId = 901, Author = "reviewer", Verdict = "CHANGES_REQUESTED",
            Body = "also this", EventId = "review:901",
        }, CancellationToken.None);
        await EventuallyAsync(
            () => ProcessedEventCountAsync("ReviewAdded"),
            count => count >= 2,
            "the ignored review to be acknowledged",
            count => $"processed ReviewAdded count: {count}",
            WaitTimeout);

        var appended = await _fx.AppendedAsync();
        Assert.Equal(2, appended.OfType<RunScheduled>().Count());

        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var workflow = await state.FindWorkflowAsync(
            new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None);
        var runs = await state.ListRunsAsync(workflow!.Id, uow, CancellationToken.None);
        Assert.Equal(2, runs.Count); // the delivered run + the one wake run, nothing more
        Assert.NotNull(await state.GetActiveRunAsync(workflow.Id, uow, CancellationToken.None));
        Assert.Equal(WorkflowStatuses.Working, workflow.Status);
    }

    private static UserCommand Command(long itemNumber, long commentId) => new()
    {
        Owner = "workflow-tests",
        Repo = "fixture",
        ItemNumber = itemNumber,
        Command = "/start",
        CommentId = commentId,
        Author = "tester",
        AuthorPermission = "write",
        Text = "/start",
    };

    private sealed class FixedOptionsMonitor(EventLogOptions options) : IOptionsMonitor<EventLogOptions>
    {
        public EventLogOptions CurrentValue => options;
        public EventLogOptions Get(string? name) => options;
        public IDisposable? OnChange(Action<EventLogOptions, string?> listener) => null;
    }

    private static async Task<T> EventuallyAsync<T>(
        Func<Task<T>> read,
        Func<T, bool> predicate,
        string description,
        Func<T, string> format,
        TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        var last = default(T)!;

        do
        {
            last = await read();
            if (predicate(last))
                return last;

            // This is bounded state polling, not a timing assumption: the test proceeds
            // only after the observable database condition is satisfied.
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
        while (stopwatch.Elapsed < timeout);

        throw new TimeoutException(
            $"Timed out waiting for {description} after {timeout}. Last observation: {format(last)}");
    }
}
