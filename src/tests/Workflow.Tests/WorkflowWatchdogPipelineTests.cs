using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using PiAgent.Platform.Config;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Events.Delivery;
using PiAgent.Orchestration;
using PiAgent.Orchestration.State;
using PiAgent.Persistence;
using PiAgent.Persistence.Entities;
using PiAgent.RunWorker;
using PiAgent.RunWorker.Docker;
using PiAgent.RunWorker.Incus;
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
                orch_workflow,
                repository
            RESTART IDENTITY CASCADE
            """))
        {
            await command.ExecuteNonQueryAsync();
        }

        // the registered repository comes from the repository registry in Postgres (ADR-0011),
        // seeded through the fixture's DbContext — not from a config-plane file
        await using (var context = await _fx.ContextFactory.CreateDbContextAsync())
        {
            context.Repositories.Add(new RepositoryEntity
            {
                Owner = "workflow-tests",
                Name = "watchdog-fixture",
                Enabled = true,
                DefaultBranch = "main",
            });
            await context.SaveChangesAsync();
        }

        var configRoot = Path.Combine(_workspaceRoot, "config");
        Directory.CreateDirectory(configRoot);
        // the fixture settings file (ADR-0011): the Run Worker's group with the grace at
        // zero — the exited container below is failed on the first sweep — and the
        // Orchestrator group with a zero retry budget — a failed Run parks immediately
        await File.WriteAllTextAsync(Path.Combine(configRoot, "settings.json"),
            JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["RunWorker"] = new Dictionary<string, string>
                {
                    ["RunTimeoutSeconds"] = "1",   // the running container below is failed on the first sweep
                    ["StopGraceSeconds"] = "0",   // the exited container below is failed on the first sweep
                    ["ContainerUserId"] = "1000",
                    ["IdleSweepSeconds"] = "60",
                    ["IdleVmStopMinutes"] = "10",
                    ["AgentNetwork"] = "pi-agent-net",
                    ["CallbackBaseUrl"] = "http://app-host:8080",
                    ["ImageTag"] = "latest",
                    ["ContainerStartTimeoutSeconds"] = "30",
                    ["ContainerStatusPollIntervalSeconds"] = "1",
                    ["WatchdogPollIntervalSeconds"] = "30",
                    ["WorkspaceRoot"] = "/var/lib/pi-agent/runs",
                    ["WorkspaceHostRoot"] = "",
                    ["SecretsDir"] = "",
                    ["SecretsHostDir"] = "",
                    ["ProvisionMode"] = "Direct",
                    ["StubBehavior"] = "succeed",
                    ["StubSpecApproval"] = "false",
                    ["IncusCallbackPort"] = "8080",
                },
                ["Bridge"] = new Dictionary<string, object>
                {
                    ["HttpDeliveryTimeoutSeconds"] = 30,
                    ["RetryBackoffSeconds"] = new[] { 1, 2, 4, 8, 16, 30 },
                    ["TerminalRetryIntervalSeconds"] = 30,
                    ["EmptySpoolPollIntervalMs"] = 200,
                    ["RpcCommandTimeoutMs"] = 60000,
                    ["StopSettleWaitMs"] = 30000,
                    ["StdinGraceMs"] = 10000,
                    ["SigtermGraceMs"] = 5000,
                    ["ChildProcessPollIntervalMs"] = 250,
                    ["ChildProcessWaitIntervalMs"] = 3000,
                    ["InputFile"] = "/run/input.json",
                    ["Workspace"] = "/workspace",
                    ["SessionDir"] = "/session",
                    ["LogsDir"] = "/logs",
                    ["SpoolDir"] = "/spool",
                    ["MaxLogMb"] = 50,
                    ["GitAuthorName"] = "pi-coder-agent",
                    ["GitAuthorEmail"] = "pi-coder-agent@users.noreply.github.com",
                    ["AgentManifest"] = "/opt/pi-agent/profile/agent.json",
                    ["CcCompletionGuard"] = "",
                    ["StubStayAlive"] = false,
                },
                ["Docker"] = new Dictionary<string, object>
                {
                    ["SocketPath"] = "/var/run/docker.sock",
                    ["SocketConnectTimeoutSeconds"] = 5,
                    ["ReadinessConnectTimeoutSeconds"] = 2,
                    ["ReadinessRequestTimeoutSeconds"] = 3,
                },
                ["Incus"] = new Dictionary<string, object>
                {
                    // direct mode never reads the Incus group; the keys ride along so the
                    // fixture file mirrors the committed one
                    ["VmCpu"] = 6,
                    ["VmMemory"] = "6GiB",
                    ["MaxActiveVms"] = 3,
                    ["DaemonPortBase"] = 23000,
                    ["DaemonPortRange"] = 200,
                    ["VmStartTimeoutSeconds"] = 120,
                    ["DaemonRestartTimeoutSeconds"] = 30,
                    ["VmAgentBootTimeoutSeconds"] = 60,
                    ["WorkspaceRoot"] = "/var/lib/pi-agent/workspaces",
                    ["DaemonDropInName"] = "40-tcp-listener.conf",
                    ["BridgeNetwork"] = "incusbr0",
                    ["DockerDaemonPort"] = 2375,
                    ["BaseImageAlias"] = "azh-run-base",
                    ["BaseImageBuildVm"] = "azh-img-build",
                    ["OperationWaitSeconds"] = 600,
                    ["ConnectTimeoutSeconds"] = 5,
                    ["ReadinessTimeoutSeconds"] = 3,
                    ["AgentBootPollIntervalSeconds"] = 1,
                    ["DaemonPollIntervalSeconds"] = 1,
                },
                ["Orchestrator"] = new Dictionary<string, object>
                {
                    ["MinCommandPermission"] = "write",
                    ["WorkerProfile"] = "azh-worker",
                    ["MaxRunRetries"] = 0,
                    ["DefaultBranchFallback"] = "main",
                    ["ProfileSecrets"] = new Dictionary<string, string[]>
                    {
                        ["azh-worker"] = ["github-write-pat.txt", "auth.json"],
                        ["stub"] = [],
                    },
                    ["StatusLabels"] = new[] { "grilling", "writing-spec", "implementing", "verifying", "delivered" },
                    ["AwaitingUserLabel"] = "awaiting-user",
                    ["ProfileResumeSession"] = new Dictionary<string, bool> { ["azh-worker"] = true },
                },
                ["EventLog"] = new Dictionary<string, object>
                {
                    ["PollIntervalSeconds"] = 1,
                    ["VisibilityTimeoutSeconds"] = 30,
                    ["MaxAttempts"] = 3,
                    ["Batch"] = 10,
                },
            }));

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["RunWorker:ProvisionMode"] = "direct",
            ["Workers:Orchestrator:Enabled"] = "true",
            ["Workers:Publisher:Enabled"] = "false",
            ["Workers:GithubSync:Enabled"] = "false",
            ["Workers:RunWorker:Enabled"] = "false",
            ["RunWorker:WorkspaceRoot"] = Path.Combine(_workspaceRoot, "runs"),
            ["RunWorker:SecretsDir"] = "",
            ["RunWorker:SecretsHostDir"] = "",
            ["PI_AGENT_CONFIG_DIR"] = configRoot,
        };

        _host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureAppConfiguration((_, configuration) =>
                configuration.AddSettingsFile(configRoot).AddInMemoryCollection(settings))
            .ConfigureServices((context, services) =>
            {
                services.AddEventLog(context.Configuration);
                WorkflowTestServices.UseSharedEventLog(services, _fx);
                services.AddPiPersistence(context.Configuration);
                services.AddOrchestrator(context.Configuration);
                services.AddOptions<RunWorkerOptions>()
                    .Bind(context.Configuration.GetSection(RunWorkerOptions.SectionName));
                services.AddSettingsGroup<RunWorkerOptions>(
                    context.Configuration, RunWorkerOptions.SectionName, RunWorkerOptions.Validate);
                WorkflowTestServices.UseSharedRunRegistry(services, _fx);
                services.AddSingleton<IContainerProvisioner>(_provisioner);
                // the consumer runs in the direct posture here: the VM manager seam no-ops, and the
                // substrate source answers the host daemon for every workflow (ADR-0010, #85)
                services.AddSingleton<IWorkflowVmManager>(NullWorkflowVmManager.Instance);
                services.AddSingleton<IContainerProvisionerSource>(sp =>
                    new DirectContainerProvisionerSource(sp.GetRequiredService<IContainerProvisioner>()));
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

    private UserCommand StartCommand(long itemNumber) => new()
    {
        Owner = "workflow-tests",
        Repo = "watchdog-fixture",
        ItemNumber = itemNumber,
        Command = "/start",
        CommentId = itemNumber,
        Author = "tester",
        AuthorPermission = "write",
        Text = "/start",
    };

    [Fact]
    public async Task Exited_container_without_terminal_callback_is_failed_by_watchdog_and_parked_by_orchestrator()
    {
        const long itemNumber = 501;
        var orchestrator = _host!.Services.GetRequiredService<Orchestrator>();

        // Create the real Workflow/Run state through the production Orchestrator.
        // Invoke the production Run Worker consumer once before host startup so the watchdog
        // finds a durable in-flight registry row in its immediate first sweep.
        await orchestrator.HandleUserCommandAsync(StartCommand(itemNumber), causationId: 1, CancellationToken.None);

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
                && value.Workflow.Status == WorkflowStatuses.WaitingForHuman,
            "Orchestrator to park the Workflow after watchdog failure with zero retry budget",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");

        Assert.Equal(WorkflowStatuses.WaitingForHuman, final.Workflow.Status);
        Assert.Equal(RunStatuses.Failed, final.Run.Status);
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

        await orchestrator.HandleUserCommandAsync(StartCommand(itemNumber), causationId: 3, CancellationToken.None);
        var scheduled = Assert.Single((await _fx.AppendedAsync()).OfType<RunScheduled>());
        await _host.Services.GetRequiredService<RunWorkerConsumer>().HandleAsync(
            scheduled, attempt: 1, causationId: 3, CancellationToken.None);

        Assert.Single(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());
        _provisioner.NextSnapshot = new ContainerSnapshot(
            "exited", 0, false, DateTime.UtcNow.AddMinutes(-1));

        var callback = new AgentCallback
        {
            RunId = scheduled.RunId,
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
            value => value.Run.Status == RunStatuses.Succeeded,
            "Orchestrator to complete the Run instead of accepting watchdog failure",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");

        // the run delivered no reported PR — the incomplete-delivery park, not the failure (T3)
        Assert.Equal(WorkflowStatuses.WaitingForHuman, final.Workflow.Status);
        Assert.Empty(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());
        Assert.DoesNotContain(await _fx.AppendedAsync(),
            e => e is RunFailed failed && failed.RunId == scheduled.RunId);
    }

    [Fact]
    public async Task Running_container_without_terminal_callback_is_failed_by_watchdog_timeout()
    {
        const long itemNumber = 502;
        var orchestrator = _host!.Services.GetRequiredService<Orchestrator>();

        await orchestrator.HandleUserCommandAsync(StartCommand(itemNumber), causationId: 2, CancellationToken.None);
        var scheduled = Assert.Single((await _fx.AppendedAsync()).OfType<RunScheduled>());
        Assert.Equal("running", _provisioner.NextSnapshot.State);

        await _host.Services.GetRequiredService<RunWorkerConsumer>().HandleAsync(
            scheduled, attempt: 1, causationId: 2, CancellationToken.None);

        Assert.Single(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());
        // the run's elapsed time must exceed RunTimeoutSeconds (a positive setting, ADR-0011)
        // before the first sweep — age the run past the 1s fixture ceiling
        await Task.Delay(1200);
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
                && value.Workflow.Status == WorkflowStatuses.WaitingForHuman,
            "Orchestrator to park the Workflow after watchdog timeout with zero retry budget",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");

        Assert.Equal(WorkflowStatuses.WaitingForHuman, final.Workflow.Status);
        Assert.Equal(RunStatuses.Failed, final.Run.Status);
        Assert.Empty(await _host.Services.GetRequiredService<RunRegistryStore>().LoadUnfinishedAsync());
        Assert.Single(await _fx.AppendedAsync(),
            e => e is PublishComment notification
                && notification.EntityNumber == itemNumber
                && notification.Body.Contains("failed after 1 attempts", StringComparison.Ordinal));
    }

    private async Task<(WorkflowRow Workflow, RunRow Run)> ReadStateAsync(
        IOrchestrationState state, long runId)
    {
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var run = await state.GetRunAsync(runId, uow, CancellationToken.None);
        var workflow = await state.GetWorkflowAsync(run.WorkflowId, uow, CancellationToken.None);
        return (workflow, run);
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
            string container, TimeSpan timeout, TimeSpan pollInterval, CancellationToken cancellationToken) =>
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

        public Task EnsureNetworkAsync(string network, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
