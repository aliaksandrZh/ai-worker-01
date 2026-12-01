using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Orchestration;
using PiAgent.Orchestration.State;
using PiAgent.Persistence;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Workflow.Tests;

/// <summary>
/// Exercises the plan approval gate through the production EventLog and Orchestrator consumers.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowPlanApprovalPipelineTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);
    private readonly PostgresFixture _fx;
    private readonly string _configRoot = Path.Combine(
        Path.GetTempPath(), "pi-agent-plan-approval-tests", Guid.NewGuid().ToString("N"));
    private IHost? _host;

    public WorkflowPlanApprovalPipelineTests(PostgresFixture fx)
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

        Directory.CreateDirectory(_configRoot);
        await File.WriteAllTextAsync(Path.Combine(_configRoot, "repositories.json"), """
            {
              "repositories": [
                {
                  "owner": "workflow-tests",
                  "name": "approval-fixture",
                  "enabled": true,
                  "default_branch": "main"
                }
              ]
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(_configRoot, "system.json"), "{}");

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["EventLog:PollIntervalSeconds"] = "1",
            ["EventLog:VisibilityTimeoutSeconds"] = "30",
            ["EventLog:MaxAttempts"] = "3",
            ["EventLog:Batch"] = "10",
            ["Workers:Orchestrator:Enabled"] = "true",
            ["Orchestrator:PlanApprovalRequired"] = "true",
            ["Orchestrator:ManualAcceptanceRequired"] = "false",
            ["PI_AGENT_CONFIG_DIR"] = _configRoot,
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
    public async Task Implementation_requires_plan_approval_and_approval_does_not_start_implementation_automatically()
    {
        const long itemNumber = 401;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        await log.AppendAsync(Command(itemNumber, "/plan", 1), CancellationToken.None);

        var initial = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Orchestrator to schedule the Plan Run",
            events => $"RunScheduled count: {events.Length}");
        var planRun = Assert.Single(initial);
        Assert.Equal("planner", planRun.Input.Profile);

        await log.AppendAsync(new PlanSaved
        {
            Owner = "workflow-tests",
            Repo = "approval-fixture",
            ItemNumber = itemNumber,
            WorkflowId = planRun.WorkflowId,
            TaskId = planRun.TaskId,
            RunId = planRun.RunId,
            Goals = "Implement only after the plan is approved",
            Scope = "Plan approval policy",
            AcceptanceCriteria = "The gate is enforced by the Orchestrator",
            Steps = null,
        }, CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishComment>()
                .Any(e => e.EntityNumber == itemNumber && e.Kind == PublishCommentKind.Plan),
            published => published,
            "OrchestratorAgent to publish the plan",
            published => $"plan comment published: {published}");

        await log.AppendAsync(new RunProcessing
        {
            Owner = "workflow-tests",
            Repo = "approval-fixture",
            ItemNumber = itemNumber,
            RunId = planRun.RunId,
            TaskId = planRun.TaskId,
            WorkflowId = planRun.WorkflowId,
        }, CancellationToken.None);
        await log.AppendAsync(new RunCompleted
        {
            Owner = "workflow-tests",
            Repo = "approval-fixture",
            ItemNumber = itemNumber,
            RunId = planRun.RunId,
            TaskId = planRun.TaskId,
            WorkflowId = planRun.WorkflowId,
        }, CancellationToken.None);

        await EventuallyAsync(
            () => ReadStateAsync(state, planRun.RunId!.Value),
            value => value.Workflow.PlanApproved == false
                && value.Task.Status == TaskStatuses.Succeeded
                && value.Run.Status == RunStatuses.Succeeded,
            "Orchestrator to complete the Plan while keeping approval pending",
            value => $"Approved={value.Workflow.PlanApproved}, Task={value.Task.Status}, Run={value.Run.Status}");

        await log.AppendAsync(Command(itemNumber, "/code", 2), CancellationToken.None);

        var rejection = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishComment>()
                .Where(e => e.EntityNumber == itemNumber)
                .FirstOrDefault(e => e.Body.Contains("implementation requires an approved plan", StringComparison.Ordinal)),
            comment => comment is not null,
            "Orchestrator to reject implementation before plan approval",
            comment => $"rejection present: {comment is not null}");
        Assert.NotNull(rejection);
        Assert.Single(await _fx.AppendedAsync(),
            e => e is RunScheduled scheduledRun && scheduledRun.Input.ItemNumber == itemNumber);

        await log.AppendAsync(new UserDecision
        {
            Owner = "workflow-tests",
            Repo = "approval-fixture",
            ItemNumber = itemNumber,
            Kind = DecisionKind.PlanApproved,
            Author = "tester",
            Text = "Approved",
        }, CancellationToken.None);

        await EventuallyAsync(
            () => ReadWorkflowAsync(state, planRun.WorkflowId!.Value),
            workflow => workflow.PlanApproved,
            "Orchestrator to persist plan approval",
            workflow => $"PlanApproved={workflow.PlanApproved}");

        // Approval only unlocks the gate. It must not autonomously create an Implement Run.
        Assert.Single(await _fx.AppendedAsync(),
            e => e is RunScheduled scheduledRun && scheduledRun.Input.ItemNumber == itemNumber);

        await log.AppendAsync(Command(itemNumber, "/code", 3), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Orchestrator to admit implementation after approval and a new /code command",
            events => $"RunScheduled count: {events.Length}");

        var implementRun = scheduled[1];
        Assert.Equal("coder", implementRun.Input.Profile);
        Assert.Equal("/code", implementRun.Input.Command);
        Assert.NotEqual(planRun.TaskId, implementRun.TaskId);

        var final = await ReadStateAsync(state, implementRun.RunId!.Value);
        Assert.True(final.Workflow.PlanApproved);
        Assert.Equal(TaskTypes.Implement, final.Task.Type);
        Assert.Equal(TaskStatuses.Queued, final.Task.Status);
        Assert.Equal(2, await CountProcessedCommandsAsync(2, 3));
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

    private async Task<int> CountProcessedCommandsAsync(long firstCommentId, long secondCommentId)
    {
        await using var command = _fx.DataSource.CreateCommand("""
            SELECT COUNT(*)
            FROM events
            WHERE type = 'UserCommand'
              AND processed_at IS NOT NULL
              AND (payload->>'commentId')::bigint IN (@first, @second)
            """);
        command.Parameters.AddWithValue("first", firstCommentId);
        command.Parameters.AddWithValue("second", secondCommentId);
        return (int)(long)(await command.ExecuteScalarAsync())!;
    }

    private static UserCommand Command(long itemNumber, string command, long commentId) => new()
    {
        Owner = "workflow-tests",
        Repo = "approval-fixture",
        ItemNumber = itemNumber,
        Command = command,
        CommentId = commentId,
        Author = "tester",
        AuthorPermission = "write",
        Text = command,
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
}
