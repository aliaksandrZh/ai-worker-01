using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Orchestration;
using PiAgent.Orchestration.State;
using PiAgent.Persistence;
using PiAgent.RunWorker;
using PiAgent.RunWorker.Docker;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.Workflow.Tests;

/// <summary>
/// Exercises the production Run Worker watchdog with real PostgreSQL/EventLog and
/// the production Orchestrator consumers. The container exit is deterministic and fake.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowWatchdogPipelineTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);
    private readonly PostgresFixture _fx;
    private readonly RecordingProvisioner _provisioner = new();
    private readonly string _workspaceRoot = Path.Combine(
        Path.GetTempPath(), "pi-agent-workflow-watchdog-tests", Guid.NewGuid().ToString("N"));
    private IHost? _host;

    public WorkflowWatchdogPipelineTests(PostgresFixture fx)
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

        var configRoot = Path.Combine(_workspaceRoot, "config");
        Directory.CreateDirectory(configRoot);
        await File.WriteAllTextAsync(Path.Combine(configRoot, "repositories.json"), """
            {
              "repositories": [
                {
                  "owner": "workflow-tests",
                  "name": "watchdog-fixture",
                  "enabled": true,
                  "default_branch": "main"
                }
              ]
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(configRoot, "system.json"), "{}");

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["EventLog:PollIntervalSeconds"] = "1",
            ["EventLog:VisibilityTimeoutSeconds"] = "30",
            ["EventLog:MaxAttempts"] = "3",
            ["EventLog:Batch"] = "10",
            ["Workers:Orchestrator:Enabled"] = "true",
            ["Orchestrator:PlanApprovalRequired"] = "false",
            ["Orchestrator:MaxRunRetries"] = "0",
            ["RunWorker:WorkspaceRoot"] = Path.Combine(_workspaceRoot, "runs"),
            ["RunWorker:SecretsDir"] = "",
            ["RunWorker:SecretsHostDir"] = "",
            ["RunWorker:RunTimeoutSeconds"] = "0",
            ["RunWorker:StopGraceSeconds"] = "0",
            ["PI_AGENT_CONFIG_DIR"] = configRoot,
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
                services.AddOptions<RunWorkerOptions>()
                    .Bind(context.Configuration.GetSection(RunWorkerOptions.SectionName));
                WorkflowTestServices.UseSharedRunRegistry(services, _fx);
                services.AddSingleton<IContainerProvisioner>(_provisioner);
                services.AddSingleton<RunWorkerConsumer>();
                services.AddHostedService<RunWatchdog>();
            })
            .Build();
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
    public async Task Exited_container_without_terminal_callback_is_failed_by_watchdog_and_parked_by_orchestrator()
    {
        const long itemNumber = 501;
        var orchestrator = _host!.Services.GetRequiredService<Orchestrator>();
        var command = new UserCommand
        {
            Owner = "workflow-tests",
            Repo = "watchdog-fixture",
            ItemNumber = itemNumber,
            Command = "/plan",
            CommentId = itemNumber,
            Author = "tester",
            AuthorPermission = "write",
            Text = "/plan",
        };

        // Create the real Workflow/Task/Run state through the production Orchestrator.
        // Invoke the production Run Worker consumer once before host startup so the watchdog
        // finds a durable in-flight registry row in its immediate first sweep.
        await orchestrator.HandleUserCommandAsync(command, causationId: 1, CancellationToken.None);

        var scheduled = Assert.Single((await _fx.AppendedAsync()).OfType<RunScheduled>());
        _provisioner.NextSnapshot = new ContainerSnapshot(
            "exited", 0, false, DateTime.UtcNow.AddMinutes(-1));

        await _host.Services.GetRequiredService<RunWorkerConsumer>().HandleAsync(
            scheduled, attempt: 1, causationId: 1, CancellationToken.None);

        Assert.Single(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());
        Assert.Contains(await _fx.AppendedAsync(),
            e => e is RunProcessing processing && processing.RunId == scheduled.RunId);

        await _host.StartAsync();

        var failed = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunFailed>()
                .Where(e => e.RunId == scheduled.RunId).ToArray(),
            events => events.Length == 1,
            "Watchdog to settle an exited container without a terminal callback",
            events => $"RunFailed count: {events.Length}");

        Assert.Contains("container exited without a terminal callback", Assert.Single(failed).Cause);
        Assert.Single(_provisioner.StoppedContainers);

        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var final = await EventuallyAsync(
            () => ReadStateAsync(state, scheduled.RunId!.Value),
            value => value.Run.Status == RunStatuses.Failed
                && value.Task.Status == TaskStatuses.WaitingForHuman,
            "Orchestrator to park the Task after watchdog failure with zero retry budget",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");

        Assert.Equal(WorkflowStatuses.Active, final.Workflow.Status);
        Assert.Equal(RunStatuses.Failed, final.Run.Status);
        Assert.Equal(TaskStatuses.WaitingForHuman, final.Task.Status);
        Assert.Empty(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());
        Assert.Single(await _fx.AppendedAsync(),
            e => e is PublishComment notification
                && notification.EntityNumber == itemNumber
                && notification.Body.Contains("failed after 1 attempts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Recorded_terminal_callback_wins_over_watchdog_grace_period()
    {
        const long itemNumber = 503;
        const string eventId = "watchdog-recorded-terminal-callback";
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var orchestrator = _host.Services.GetRequiredService<Orchestrator>();
        var command = new UserCommand
        {
            Owner = "workflow-tests",
            Repo = "watchdog-fixture",
            ItemNumber = itemNumber,
            Command = "/plan",
            CommentId = itemNumber,
            Author = "tester",
            AuthorPermission = "write",
            Text = "/plan",
        };

        await orchestrator.HandleUserCommandAsync(command, causationId: 3, CancellationToken.None);
        var scheduled = Assert.Single((await _fx.AppendedAsync()).OfType<RunScheduled>());
        await _host.Services.GetRequiredService<RunWorkerConsumer>().HandleAsync(
            scheduled, attempt: 1, causationId: 3, CancellationToken.None);

        Assert.Single(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());
        _provisioner.NextSnapshot = new ContainerSnapshot(
            "exited", 0, false, DateTime.UtcNow.AddMinutes(-1));

        var callback = new AgentCallback
        {
            RunId = scheduled.RunId,
            TaskId = scheduled.TaskId,
            WorkflowId = scheduled.WorkflowId,
            Route = "completed",
            EventId = eventId,
            Body = JsonSerializer.Serialize(new
            {
                sessionId = scheduled.Input.SessionId,
                result = new { branch = "agent/watchdog-race", commitSha = "watchdog-race-sha" },
            }),
        };
        await log.AppendAsync(callback, CancellationToken.None);

        // Start the watchdog only after the terminal callback is durably recorded.
        // The Run Worker consumer is deliberately not hosted here, so the callback remains
        // pending while the watchdog performs its first sweep.
        await _host.StartAsync();
        await EventuallyAsync(
            () => Task.FromResult(_provisioner.SnapshotReads),
            reads => reads > 0,
            "Watchdog to inspect the exited container",
            reads => $"container snapshot reads: {reads}");

        Assert.DoesNotContain(await _fx.AppendedAsync(),
            e => e is RunFailed failed && failed.RunId == scheduled.RunId);
        Assert.Single(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());

        await _host.Services.GetRequiredService<RunWorkerConsumer>().HandleAsync(
            callback, attempt: 1, causationId: 4, CancellationToken.None);

        var completed = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunCompleted>()
                .Where(e => e.RunId == scheduled.RunId).ToArray(),
            events => events.Length == 1,
            "Run Worker to settle the already-recorded terminal callback",
            events => $"RunCompleted count: {events.Length}");

        Assert.Single(completed);
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var final = await EventuallyAsync(
            () => ReadStateAsync(state, scheduled.RunId!.Value),
            value => value.Run.Status == RunStatuses.Succeeded
                && value.Task.Status == TaskStatuses.Succeeded,
            "Orchestrator to complete the Run instead of accepting watchdog failure",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");

        Assert.Equal(WorkflowStatuses.Active, final.Workflow.Status);
        Assert.Empty(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());
        Assert.DoesNotContain(await _fx.AppendedAsync(),
            e => e is RunFailed failed && failed.RunId == scheduled.RunId);
    }

    [Fact]
    public async Task Running_container_without_terminal_callback_is_failed_by_watchdog_timeout()
    {
        const long itemNumber = 502;
        var orchestrator = _host!.Services.GetRequiredService<Orchestrator>();
        var command = new UserCommand
        {
            Owner = "workflow-tests",
            Repo = "watchdog-fixture",
            ItemNumber = itemNumber,
            Command = "/plan",
            CommentId = itemNumber,
            Author = "tester",
            AuthorPermission = "write",
            Text = "/plan",
        };

        await orchestrator.HandleUserCommandAsync(command, causationId: 2, CancellationToken.None);
        var scheduled = Assert.Single((await _fx.AppendedAsync()).OfType<RunScheduled>());
        Assert.Equal("running", _provisioner.NextSnapshot.State);

        await _host.Services.GetRequiredService<RunWorkerConsumer>().HandleAsync(
            scheduled, attempt: 1, causationId: 2, CancellationToken.None);

        Assert.Single(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());
        await _host.StartAsync();

        var failed = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunFailed>()
                .Where(e => e.RunId == scheduled.RunId).ToArray(),
            events => events.Length == 1,
            "Watchdog to fail a running container that never reported completion",
            events => $"RunFailed count: {events.Length}");

        Assert.Equal("watchdog timeout", Assert.Single(failed).Cause);
        Assert.Equal(2, _provisioner.StoppedContainers.Count);

        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var final = await EventuallyAsync(
            () => ReadStateAsync(state, scheduled.RunId!.Value),
            value => value.Run.Status == RunStatuses.Failed
                && value.Task.Status == TaskStatuses.WaitingForHuman,
            "Orchestrator to park the Task after watchdog timeout with zero retry budget",
            value => $"Run={value.Run.Status}, Task={value.Task.Status}");

        Assert.Equal(WorkflowStatuses.Active, final.Workflow.Status);
        Assert.Equal(RunStatuses.Failed, final.Run.Status);
        Assert.Equal(TaskStatuses.WaitingForHuman, final.Task.Status);
        Assert.Empty(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());
        Assert.Single(await _fx.AppendedAsync(),
            e => e is PublishComment notification
                && notification.EntityNumber == itemNumber
                && notification.Body.Contains("failed after 1 attempts", StringComparison.Ordinal));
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

    private sealed class RecordingProvisioner : IContainerProvisioner
    {
        public ContainerSnapshot NextSnapshot { get; set; } = new("running", null, null);
        public List<string> StoppedContainers { get; } = [];
        public int SnapshotReads { get; private set; }

        public Task<bool> ImageExistsAsync(string image, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<string?> CreateContainerAsync(ContainerPlan plan, CancellationToken cancellationToken) =>
            Task.FromResult<string?>("fake-container-" + plan.Name);

        public Task<bool> StartAndWaitRunningAsync(
            string container, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<ContainerSnapshot> GetContainerStateAsync(
            string container, CancellationToken cancellationToken)
        {
            SnapshotReads++;
            return Task.FromResult(NextSnapshot);
        }

        public Task<bool> StopAsync(string container, CancellationToken cancellationToken)
        {
            StoppedContainers.Add(container);
            return Task.FromResult(true);
        }

        public Task<bool> RemoveAsync(string container, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }
}
