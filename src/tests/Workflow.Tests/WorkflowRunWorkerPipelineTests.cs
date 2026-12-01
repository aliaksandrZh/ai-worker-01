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
            ["Orchestrator:ManualAcceptanceRequired"] = "false",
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
        Assert.Single(_provisioner.Plans);
        Assert.Equal("agent-planner:latest", _provisioner.Plans[0].Image);
        Assert.Contains(_workspaceRoot + "/run-" + runScheduled.RunId + "/workspace:/workspace",
            _provisioner.Plans[0].Binds);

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
        public List<PublishComment> Comments { get; } = [];
        public List<PublishPr> PullRequests { get; } = [];
        public List<PublishReview> Reviews { get; } = [];

        public Task<long> CreateCommentAsync(PublishComment evt, CancellationToken ct)
        {
            Comments.Add(evt);
            return Task.FromResult(123L);
        }

        public Task<long> CreateOrUpdatePrAsync(PublishPr evt, CancellationToken ct)
        {
            PullRequests.Add(evt);
            return Task.FromResult(456L);
        }

        public Task<long> SubmitReviewAsync(PublishReview evt, CancellationToken ct)
        {
            Reviews.Add(evt);
            return Task.FromResult(789L);
        }

        public Task MoveBoardItemAsync(PublishBoardMove evt, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class RecordingProvisioner : IContainerProvisioner
    {
        public List<ContainerPlan> Plans { get; } = [];
        public List<string> StoppedContainers { get; } = [];

        public Task<bool> ImageExistsAsync(string image, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<string?> CreateContainerAsync(ContainerPlan plan, CancellationToken cancellationToken)
        {
            Plans.Add(plan);
            return Task.FromResult<string?>("fake-container-" + plan.Name);
        }

        public Task<bool> StartAndWaitRunningAsync(
            string container, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<ContainerSnapshot> GetContainerStateAsync(
            string container, CancellationToken cancellationToken) =>
            Task.FromResult(new ContainerSnapshot("running", null, null));

        public Task<bool> StopAsync(string container, CancellationToken cancellationToken)
        {
            StoppedContainers.Add(container);
            return Task.FromResult(true);
        }

        public Task<bool> RemoveAsync(string container, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }
}
