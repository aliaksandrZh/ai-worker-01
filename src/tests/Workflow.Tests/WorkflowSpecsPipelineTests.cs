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
/// The standalone spec/requirements publication beats against the real consumer loop:
/// a submitted spec or triage requirements publishes one comment keyed on the Run — a
/// resumed Run's revision publishes a fresh comment instead of being deduplicated away.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowSpecsPipelineTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);
    private readonly PostgresFixture _fx;
    private IHost? _host;

    public WorkflowSpecsPipelineTests(PostgresFixture fx)
    {
        _fx = fx;
    }

    public async Task InitializeAsync()
    {
        await _fx.ResetAsync();

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["EventLog:PollIntervalSeconds"] = "1",
            ["EventLog:VisibilityTimeoutSeconds"] = "30",
            ["EventLog:MaxAttempts"] = "3",
            ["EventLog:Batch"] = "10",
            ["Workers:Orchestrator:Enabled"] = "true",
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
    public async Task To_spec_command_schedules_a_tech_lead_run()
    {
        const long itemNumber = 201;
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

        var task = await state.GetActiveTaskAsync(workflow.Id, uow, CancellationToken.None);
        Assert.NotNull(task);
        Assert.Equal(TaskTypes.ToSpec, task.Type);
        Assert.Equal(1, await state.CountTasksAsync(workflow.Id, TaskTypes.ToSpec, uow, CancellationToken.None));
        Assert.Equal("tech-lead", Assert.Single(scheduled).Input.Profile);
    }

    [Fact]
    public async Task Specs_submitted_publishes_one_comment_per_run()
    {
        var (workflowId, taskId, run1, workflow) = await SeedTaskAsync(202, TaskTypes.ToSpec);
        var log = _host!.Services.GetRequiredService<IEventLog>();

        var run2 = await SeedRunAsync(workflow, taskId);

        await log.AppendAsync(Specs(202, workflowId, taskId, run1, "## Spec v1"), CancellationToken.None);
        await log.AppendAsync(Specs(202, workflowId, taskId, run2, "## Spec v2"), CancellationToken.None);

        var published = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishComment>().ToArray(),
            events => events.Length == 2,
            "two PublishComment events",
            events => $"PublishComment count: {events.Length}",
            WaitTimeout);

        Assert.All(published, c => Assert.Equal(PublishCommentKind.Notification, c.Kind));
        Assert.Equal("## Spec v1", Assert.Single(published, c => c.IdempotencyKey == $"specs:{workflowId}:{taskId}:{run1}").Body);
        Assert.Equal("## Spec v2", Assert.Single(published, c => c.IdempotencyKey == $"specs:{workflowId}:{taskId}:{run2}").Body);
    }

    [Fact]
    public async Task Specs_submitted_for_another_task_type_is_ignored()
    {
        var (workflowId, taskId, runId, _) = await SeedTaskAsync(203, TaskTypes.Triage);
        var log = _host!.Services.GetRequiredService<IEventLog>();

        await log.AppendAsync(Specs(203, workflowId, taskId, runId, "## Spec"), CancellationToken.None);

        await EventuallyAsync(
            ProcessedSpecsCountAsync,
            count => count == 1,
            "the SpecsSubmitted event to be acknowledged",
            count => $"processed SpecsSubmitted count: {count}",
            WaitTimeout);

        Assert.Empty((await _fx.AppendedAsync()).OfType<PublishComment>());
    }

    [Fact]
    public async Task Requirements_submitted_publishes_with_the_run_key()
    {
        var (workflowId, taskId, runId, _) = await SeedTaskAsync(204, TaskTypes.Triage);
        var log = _host!.Services.GetRequiredService<IEventLog>();

        await log.AppendAsync(new RequirementsSubmitted
        {
            Owner = "workflow-tests",
            Repo = "fixture",
            ItemNumber = 204,
            TaskId = taskId,
            RunId = runId,
            WorkflowId = workflowId,
            Requirements = "## Clarified requirements",
        }, CancellationToken.None);

        var published = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishComment>().ToArray(),
            events => events.Length == 1,
            "one PublishComment event",
            events => $"PublishComment count: {events.Length}",
            WaitTimeout);

        Assert.Equal("## Clarified requirements", Assert.Single(published).Body);
        Assert.Equal($"triage:{workflowId}:{taskId}:{runId}", Assert.Single(published).IdempotencyKey);
    }

    private async Task<long> ProcessedSpecsCountAsync()
    {
        await using var command = _fx.DataSource.CreateCommand(
            "SELECT COUNT(*) FROM events WHERE type = 'SpecsSubmitted' AND processed_at IS NOT NULL");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    // the events table carries a foreign key on run_id — runs must exist, not be fabricated
    private async Task<(long WorkflowId, long TaskId, long RunId, WorkflowRow Workflow)> SeedTaskAsync(long itemNumber, string taskType)
    {
        var state = _host!.Services.GetRequiredService<IOrchestrationState>();
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var workflow = await state.GetOrCreateWorkflowAsync(
            new ItemRef("workflow-tests", "fixture", itemNumber), uow, CancellationToken.None);
        var taskId = await state.CreateTaskAsync(workflow.Id, taskType, uow, CancellationToken.None);
        var runId = await state.CreateRunAsync(taskId, RunInput(workflow), uow, CancellationToken.None);
        await uow.Events.CommitAsync(CancellationToken.None);
        return (workflow.Id, taskId, runId, workflow);
    }

    // the events table carries a foreign key on run_id — runs must exist, not be fabricated
    private async Task<long> SeedRunAsync(WorkflowRow workflow, long taskId)
    {
        var state = _host!.Services.GetRequiredService<IOrchestrationState>();
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var runId = await state.CreateRunAsync(taskId, RunInput(workflow), uow, CancellationToken.None);
        await uow.Events.CommitAsync(CancellationToken.None);
        return runId;
    }

    private static RunInput RunInput(WorkflowRow workflow) => new()
    {
        Owner = workflow.Owner,
        Repo = workflow.Repo,
        ItemNumber = workflow.ItemNumber,
        Command = "test",
        PrNumber = null,
        PlanCommentId = 0,
        Profile = "tech-lead",
        AgentBranch = null,
        DefaultBranch = "main",
        ReviewHeadSha = null,
        SessionId = Guid.NewGuid().ToString("N"),
    };

    private static SpecsSubmitted Specs(long itemNumber, long workflowId, long taskId, long runId, string body) => new()
    {
        Owner = "workflow-tests",
        Repo = "fixture",
        ItemNumber = itemNumber,
        TaskId = taskId,
        RunId = runId,
        WorkflowId = workflowId,
        Specs = body,
    };

    private static UserCommand Command(long itemNumber, long commentId) => new()
    {
        Owner = "workflow-tests",
        Repo = "fixture",
        ItemNumber = itemNumber,
        Command = "/to-spec",
        CommentId = commentId,
        Author = "tester",
        AuthorPermission = "write",
        Text = "/to-spec",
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
