using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
    private IHost? _host;

    public WorkflowEventPipelineTests(PostgresFixture fx)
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
            ["Orchestrator:PlanApprovalRequired"] = "false",
            ["Orchestrator:ManualAcceptanceRequired"] = "false",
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
            })
            .Build();

        await _host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_host is null)
            return;

        await _host.StopAsync();
        _host.Dispose();
        _host = null;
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
        Assert.Equal(WorkflowStatuses.Active, workflow.Status);

        var task = await state.GetActiveTaskAsync(workflow.Id, uow, CancellationToken.None);
        Assert.NotNull(task);
        Assert.Equal(TaskTypes.Plan, task.Type);
        Assert.Equal(TaskStatuses.Queued, task.Status);
        Assert.Equal(1, await state.CountTasksAsync(
            workflow.Id, TaskTypes.Plan, uow, CancellationToken.None));

        var run = Assert.Single(await state.ListRunsAsync(
            task.Id, RunStatuses.Scheduled, uow, CancellationToken.None));
        Assert.Equal("planner", run.Input.Profile);

        Assert.Equal(workflow.Id, scheduled[0].WorkflowId);
        Assert.Equal(task.Id, scheduled[0].TaskId);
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
        await secondHost.StopAsync();

        var appended = await _fx.AppendedAsync();
        Assert.Single(appended.OfType<RunScheduled>());

        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);

        var workflow = await state.FindWorkflowAsync(
            new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None);

        Assert.NotNull(workflow);
        Assert.Equal(1, await state.CountTasksAsync(
            workflow.Id, TaskTypes.Plan, uow, CancellationToken.None));
        Assert.NotNull(await state.GetActiveTaskAsync(workflow.Id, uow, CancellationToken.None));
    }

    [Fact]
    public async Task Concurrent_commands_for_one_workflow_create_only_one_active_task_and_run()
    {
        const long itemNumber = 103;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var orchestrator = _host.Services.GetRequiredService<Orchestrator>();
        using var secondHost = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddSingleton<IEventQueue>(_fx.Log);
                services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new EventLogOptions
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

        var appended = await _fx.AppendedAsync();
        var scheduled = Assert.Single(appended.OfType<RunScheduled>());
        Assert.Equal(itemNumber, scheduled.Input.ItemNumber);

        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var workflow = await state.FindWorkflowAsync(
            new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None);

        Assert.NotNull(workflow);
        Assert.Equal(1, await state.CountTasksAsync(
            workflow.Id, TaskTypes.Plan, uow, CancellationToken.None));
        var active = await state.GetActiveTaskAsync(workflow.Id, uow, CancellationToken.None);
        Assert.NotNull(active);
        Assert.Single(await state.ListRunsAsync(
            active.Id, RunStatuses.Scheduled, uow, CancellationToken.None));
    }

    [Fact]
    public async Task Review_accept_risk_decision_completes_the_parked_review_and_schedules_testing()
    {
        const long itemNumber = 104;
        var state = _host!.Services.GetRequiredService<IOrchestrationState>();
        long workflowId;
        long reviewTaskId;

        await using (var uow = await state.Factory.BeginAsync(null, CancellationToken.None))
        {
            var workflow = await state.GetOrCreateWorkflowAsync(
                new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None);
            workflowId = workflow.Id;
            reviewTaskId = await state.CreateTaskAsync(
                workflowId, TaskTypes.Review, uow, CancellationToken.None);
            await state.SetTaskStatusAsync(
                reviewTaskId, TaskStatuses.WaitingForHuman, uow, CancellationToken.None);
            await uow.Events.CommitAsync(CancellationToken.None);
        }

        await _host.Services.GetRequiredService<IEventLog>().AppendAsync(new UserDecision
        {
            Owner = "workflow-tests",
            Repo = "fixture",
            ItemNumber = itemNumber,
            Kind = DecisionKind.ReviewAcceptRisk,
            Author = "tester",
            Text = "Accept the remaining risk",
        }, CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "ReviewAcceptRisk to schedule the TestDesign Run",
            events => $"RunScheduled count: {events.Length}",
            WaitTimeout);

        Assert.Equal("testing", Assert.Single(scheduled).Input.Profile);
        await using var read = await state.Factory.BeginAsync(null, CancellationToken.None);
        Assert.Equal(TaskStatuses.Succeeded,
            (await state.GetTaskAsync(reviewTaskId, read, CancellationToken.None)).Status);
        Assert.Equal(TaskTypes.TestDesign,
            (await state.GetActiveTaskAsync(workflowId, read, CancellationToken.None))!.Type);
    }

    [Fact]
    public async Task Review_fixes_decision_starts_a_new_implementation_round()
    {
        const long itemNumber = 105;
        var state = _host!.Services.GetRequiredService<IOrchestrationState>();
        long workflowId;
        long reviewTaskId;

        await using (var uow = await state.Factory.BeginAsync(null, CancellationToken.None))
        {
            var workflow = await state.GetOrCreateWorkflowAsync(
                new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None);
            workflowId = workflow.Id;
            reviewTaskId = await state.CreateTaskAsync(
                workflowId, TaskTypes.Review, uow, CancellationToken.None);
            await state.SetTaskStatusAsync(
                reviewTaskId, TaskStatuses.WaitingForHuman, uow, CancellationToken.None);
            await uow.Events.CommitAsync(CancellationToken.None);
        }

        await _host.Services.GetRequiredService<IEventLog>().AppendAsync(new UserDecision
        {
            Owner = "workflow-tests",
            Repo = "fixture",
            ItemNumber = itemNumber,
            Kind = DecisionKind.ReviewFixes,
            Author = "tester",
            Text = "Please implement the requested fixes",
        }, CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "ReviewFixes to schedule a new Implement Run",
            events => $"RunScheduled count: {events.Length}",
            WaitTimeout);

        Assert.Equal("coder", Assert.Single(scheduled).Input.Profile);
        await using var read = await state.Factory.BeginAsync(null, CancellationToken.None);
        Assert.Equal(TaskStatuses.WaitingForHuman,
            (await state.GetTaskAsync(reviewTaskId, read, CancellationToken.None)).Status);
        var reviewWorkflow = await state.GetWorkflowAsync(workflowId, read, CancellationToken.None);
        Assert.Equal(1, reviewWorkflow.ReviewRounds);
        Assert.Equal(TaskTypes.Implement,
            (await state.GetActiveTaskAsync(workflowId, read, CancellationToken.None))!.Type);
    }

    private async Task<int> ProcessedUserCommandCountAsync()
    {
        await using var command = _fx.DataSource.CreateCommand(
            "SELECT COUNT(*) FROM events WHERE type = 'UserCommand' AND processed_at IS NOT NULL");
        return (int)(long)(await command.ExecuteScalarAsync())!;
    }

    private static UserCommand Command(long itemNumber, long commentId) => new()
    {
        Owner = "workflow-tests",
        Repo = "fixture",
        ItemNumber = itemNumber,
        Command = "/plan",
        CommentId = commentId,
        Author = "tester",
        AuthorPermission = "write",
        Text = "/plan",
    };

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
