using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using PiAgent.Platform.Config;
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
/// The scenario is the worker loop (ADR-0007): /start → Run → the agent's reported PR
/// → delivered at run completion; escalations park the Workflow; /resume and retries
/// start new Runs.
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
                orch_workflow
            RESTART IDENTITY CASCADE
            """))
        {
            await command.ExecuteNonQueryAsync();
        }

        // the Run Worker's group (the posture ProvisionMode is machine-plane env — not a
        // file key), the EventLog tuning and the Orchestrator group come from the fixture
        // settings file (ADR-0011); the run's profile secrets freeze from it
        var configRoot = Path.Combine(_workspaceRoot, "config");
        Directory.CreateDirectory(configRoot);
        await File.WriteAllTextAsync(Path.Combine(configRoot, "settings.json"), """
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
              },
              "GithubSync": {
                "PollIntervalSeconds": 60,
                "BotLogin": "jsxhuz",
                "PageSize": 100
              },
              "GitHub": {
                "HttpTimeoutSeconds": 30,
                "SyncPatFile": "/etc/pi-agent/secrets/github-sync-pat.txt",
                "WritePatFile": "/etc/pi-agent/secrets/github-write-pat.txt"
              },
              "RunWorker": {
                "RunTimeoutSeconds": 14400,
                "StopGraceSeconds": 60,
                "ContainerUserId": 1000,
                "IdleSweepSeconds": 60,
                "IdleVmStopMinutes": 10,
                "AgentNetwork": "pi-agent-net",
                "CallbackBaseUrl": "http://app-host:8080",
                "ImageTag": "latest",
                "WorkspaceRoot": "/var/lib/pi-agent/runs",
                "WorkspaceHostRoot": "/var/lib/pi-agent/runs",
                "SecretsDir": "/etc/pi-agent/secrets",
                "SecretsHostDir": "/etc/pi-agent/secrets",
                "ProvisionMode": "direct",
                "StubBehavior": "succeed",
                "StubSpecApproval": false,
                "IncusCallbackPort": 8080,
                "ContainerStartTimeoutSeconds": 30,
                "ContainerStatusPollIntervalSeconds": 1,
                "WatchdogPollIntervalSeconds": 30
              },
              "Docker": {
                "SocketPath": "/var/run/docker.sock",
                "SocketConnectTimeoutSeconds": 5,
                "ReadinessConnectTimeoutSeconds": 2,
                "ReadinessRequestTimeoutSeconds": 3
              },
              "Bridge": {
                "HttpDeliveryTimeoutSeconds": 30,
                "RetryBackoffSeconds": [1, 2, 4, 8, 16, 30],
                "TerminalRetryIntervalSeconds": 30,
                "EmptySpoolPollIntervalMs": 200,
                "RpcCommandTimeoutMs": 60000,
                "StopSettleWaitMs": 30000,
                "StdinGraceMs": 10000,
                "SigtermGraceMs": 5000,
                "ChildProcessPollIntervalMs": 250,
                "ChildProcessWaitIntervalMs": 3000,
                "InputFile": "/run/input.json",
                "Workspace": "/workspace",
                "SessionDir": "/session",
                "LogsDir": "/logs",
                "SpoolDir": "/spool",
                "MaxLogMb": 50,
                "GitAuthorName": "pi-coder-agent",
                "GitAuthorEmail": "pi-coder-agent@users.noreply.github.com",
                "AgentManifest": "/opt/pi-agent/profile/agent.json",
                "CcCompletionGuard": "",
                "StubStayAlive": false
              },
              // the Incus group is registered with the worker in both postures; direct mode
              // never reads it — the keys ride along so the fixture file mirrors the committed one
              "Incus": {
                "Endpoint": "https://127.0.0.1:8443",
                "CertificateFile": "/etc/pi-agent/secrets/incus-client.pem",
                "Project": "azh",
                "ServerFingerprint": "",
                "BaseImageFingerprint": "",
                "BridgeIp": "10.154.34.1",
                "RegistryPort": 5000,
                "VmCpu": 6,
                "VmMemory": "6GiB",
                "MaxActiveVms": 3,
                "DaemonPortBase": 23000,
                "DaemonPortRange": 200,
                "VmStartTimeoutSeconds": 120,
                "DaemonRestartTimeoutSeconds": 30,
                "VmAgentBootTimeoutSeconds": 60,
                "WorkspaceRoot": "/var/lib/pi-agent/workspaces",
                "DaemonDropInName": "40-tcp-listener.conf",
                "BridgeNetwork": "incusbr0",
                "DockerDaemonPort": 2375,
                "BaseImageAlias": "azh-run-base",
                "BaseImageBuildVm": "azh-img-build",
                "OperationWaitSeconds": 600,
                "ConnectTimeoutSeconds": 5,
                "ReadinessTimeoutSeconds": 3,
                "AgentBootPollIntervalSeconds": 1,
                "DaemonPollIntervalSeconds": 1
              }
            }
            """);

        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultDb"] = _fx.ConnectionString,
            ["RunWorker:ProvisionMode"] = "direct",
            ["Workers:Orchestrator:Enabled"] = "true",
            ["Workers:RunWorker:Enabled"] = "true",
            ["Workers:Publisher:Enabled"] = "true",
            ["Workers:GithubSync:Enabled"] = "false",
            ["RunWorker:WorkspaceRoot"] = _workspaceRoot,
            ["RunWorker:WorkspaceHostRoot"] = _workspaceRoot,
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

    private static UserCommand Command(long itemNumber, string command = "/start", long? commentId = null, string? text = null) => new()
    {
        Owner = "workflow-tests",
        Repo = "fixture",
        ItemNumber = itemNumber,
        Command = command,
        CommentId = commentId ?? itemNumber,
        Author = "tester",
        AuthorPermission = "write",
        Text = text,
    };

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
        Assert.Equal("agent-azh-worker:latest", firstPlan.Image);
        Assert.Contains(_workspaceRoot + "/run-" + runScheduled.Input.RunGuid + "/workspace:/workspace",
            firstPlan.Binds);

        var runInput = runScheduled.Input;
        Assert.False(string.IsNullOrWhiteSpace(runInput.SessionId));
        Assert.False(string.IsNullOrWhiteSpace(runInput.RunGuid));

        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var current = await EventuallyAsync(
            () => ReadStateAsync(state, runScheduled.RunId!.Value),
            value => value.Run.Status == RunStatuses.Processing,
            "Orchestrator to observe RunProcessing",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");

        // the Workflow's GUID id rides the run_scheduled event the worker already
        // consumes (ADR-0010): it matches the workflow row the Orchestrator created —
        // no new read path
        Assert.NotEqual(Guid.Empty, current.Workflow.Id);
        Assert.Equal(current.Workflow.Id, runScheduled.WorkflowId);

        // Simulate the callback row produced by the Bridge. The event then traverses
        // the real Run Worker consumer and the real OrchestratorAgent consumer.
        await log.AppendAsync(new AgentCallback
        {
            RunId = runScheduled.RunId,
            WorkflowId = runScheduled.WorkflowId,
            Route = "tool",
            EventId = "workflow-test-tool-call",
            Body = JsonSerializer.Serialize(new
            {
                sessionId = runInput.SessionId,
                eventId = "workflow-test-tool-call",
                toolName = "report_progress",
                args = new { status = "implementing" },
            }),
        }, CancellationToken.None);

        var labels = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<PublishLabel>().ToArray(),
            events => events.Any(l => l is { Remove: false, Label: "implementing" }),
            "OrchestratorAgent to process ProgressReported",
            events => $"PublishLabel count: {events.Length}");
        Assert.Contains(labels, l =>
            l is { Remove: false, Label: "implementing", WorkflowId: var w, RunId: var r }
            && w == runScheduled.WorkflowId && r == runScheduled.RunId);

        await EventuallyAsync(
            () => Task.FromResult(_github.Labels.Count),
            count => count >= 1,
            "Publisher to write the status label through the fake GitHub API",
            count => $"GitHub label calls: {count}");

        // The communication signals are agent-authored content only (T4): no comment
        // publication intent ever rides a tool event.
        Assert.Empty(_github.Comments);
        Assert.DoesNotContain(await _fx.AppendedAsync(), e => e is PublishComment);

        await log.AppendAsync(new AgentCallback
        {
            RunId = runScheduled.RunId,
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
                && value.Workflow.Status == WorkflowStatuses.WaitingForHuman,
            "Orchestrator to settle the Run and park the Workflow without git facts",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");

        Assert.Empty(await _host.Services.GetRequiredService<RunRegistryStore>()
            .LoadUnfinishedAsync());
        Assert.Single(_provisioner.StoppedContainers);
    }

    [Fact]
    public async Task Implement_run_reporting_its_pr_delivers_the_workflow_at_run_completion()
    {
        const long itemNumber = 205;
        const long prNumber = 205;
        const string agentBranch = "agent/workflow-test-205";
        const string headSha = "c0ffee205";
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        // the agent's direct writes are faked at the fake GitHub: the PR already exists there
        // (created agent-side), the worker only reports its URL — the control plane never
        // builds a PR
        _github.PreCreatePullRequest(prNumber, "https://github.com/workflow-tests/fixture/pull/205");

        await log.AppendAsync(Command(itemNumber), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Orchestrator to schedule the Run",
            events => $"RunScheduled count: {events.Length}");

        var run = Assert.Single(scheduled);
        Assert.Equal("azh-worker", run.Input.Profile);
        await WaitForRunProcessingAsync(run);

        // the worker pushes its branch, reports the PR it created itself, then completes
        await log.AppendAsync(ToolCallback(run, "workflow-pr-report", "report_pr_creation",
            new { prUrl = "https://github.com/workflow-tests/fixture/pull/205" }), CancellationToken.None);
        await log.AppendAsync(
            CompletedCallback(run, "workflow-implement-completed", agentBranch, headSha),
            CancellationToken.None);

        // the reported PR is the one reviews arrive on: recorded at run completion
        var finalState = await EventuallyAsync(
            () => ReadStateAsync(state, run.RunId!.Value),
            value => value.Workflow.Status == WorkflowStatuses.Delivered
                && value.Workflow.HeadPrNumber == prNumber,
            "Orchestrator to record the reported PR and mark the Workflow delivered at run completion",
            value => $"Workflow={value.Workflow.Status}, HeadPrNumber={value.Workflow.HeadPrNumber}, Run={value.Run.Status}");
        Assert.Equal(RunStatuses.Succeeded, finalState.Run.Status);
        Assert.Equal(agentBranch, finalState.Workflow.AgentBranch);
        Assert.Equal(headSha, finalState.Workflow.HeadSha);
        Assert.Equal(WorkflowStatuses.Delivered, finalState.Workflow.Status);
        Assert.Single(_provisioner.Plans);
        // the PR exists on the fake from the agent's own writes — the Publisher created nothing
        Assert.Contains(prNumber, _github.ExistingPullRequests);
    }

    [Fact]
    public async Task A_second_start_on_a_delivered_workflow_schedules_round_2()
    {
        const long itemNumber = 213;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        var firstRun = await StartRunAsync(itemNumber);
        // the agent reports the PR it created itself, then completes — the workflow delivers
        await log.AppendAsync(ToolCallback(firstRun, "round-1-pr-report", "report_pr_creation",
            new { prUrl = $"https://github.com/workflow-tests/fixture/pull/{itemNumber}" }), CancellationToken.None);
        await log.AppendAsync(
            CompletedCallback(firstRun, "round-1-completed", "agent/round-1", "sha-1"),
            CancellationToken.None);

        var afterRound1 = await EventuallyAsync(
            () => ReadStateAsync(state, firstRun.RunId!.Value),
            value => value.Workflow.Status == WorkflowStatuses.Delivered,
            "Orchestrator to mark the Workflow delivered at run completion with the reported PR",
            value => $"Workflow={value.Workflow.Status}, Run={value.Run.Status}");

        await log.AppendAsync(Command(itemNumber, commentId: itemNumber + 900), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Orchestrator to schedule the round-2 Run",
            events => $"RunScheduled count: {events.Length}");

        var round2 = scheduled[1];
        Assert.NotEqual(firstRun.RunId, round2.RunId);
        Assert.NotEqual(firstRun.Input.SessionId, round2.Input.SessionId);
        Assert.Null(round2.Input.AgentBranch); // a fresh round clones plain
        await WaitForRunProcessingAsync(round2);

        Assert.Equal(WorkflowStatuses.Working, (await ReadWorkflowAsync(state, afterRound1.Workflow.Id)).Status);
        Assert.Equal(2, _provisioner.Plans.Count);
    }

    [Fact]
    public async Task Stop_cancels_the_workflow_and_settles_the_running_run()
    {
        const long itemNumber = 209;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var run = await StartRunAsync(itemNumber);

        await log.AppendAsync(Command(itemNumber, command: "/stop", commentId: itemNumber + 800), CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunStopRequested>()
                .Count(e => e.RunId == run.RunId),
            count => count == 1,
            "Orchestrator to request stopping the cancelled Run",
            count => $"RunStopRequested count: {count}");

        var final = await EventuallyAsync(
            () => ReadStateAsync(state, run.RunId!.Value),
            value => value.Workflow.Status == WorkflowStatuses.Cancelled
                && value.Run.Status == RunStatuses.Cancelled,
            "Run Worker and Orchestrator to settle cancellation",
            value => $"Workflow={value.Workflow.Status}, Run={value.Run.Status}");

        Assert.Equal(WorkflowStatuses.Cancelled, final.Workflow.Status);
        Assert.Equal(RunStatuses.Cancelled, final.Run.Status);
        Assert.Contains(_provisioner.StoppedContainers,
            container => container == $"fake-container-pi-session-{run.Input.RunGuid}");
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
        var run = await StartRunAsync(itemNumber);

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
                && value.Run.Status == RunStatuses.Cancelled,
            "Run Worker and Orchestrator to settle the closed Workflow",
            value => $"Workflow={value.Workflow.Status}, Run={value.Run.Status}");

        Assert.Equal(WorkflowStatuses.Closed, final.Workflow.Status);
        Assert.Equal(RunStatuses.Cancelled, final.Run.Status);
        Assert.Contains(_provisioner.StoppedContainers,
            container => container == $"fake-container-pi-session-{run.Input.RunGuid}");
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
        Assert.NotEqual(firstRun.RunId, retry.RunId);
        await WaitForRunProcessingAsync(retry);

        var previous = await ReadStateAsync(state, firstRun.RunId!.Value);
        var current = await EventuallyAsync(
            () => ReadStateAsync(state, retry.RunId!.Value),
            value => value.Run.Status == RunStatuses.Processing,
            "Orchestrator to process RunProcessing for the retried Run",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");
        Assert.Equal(RunStatuses.Failed, previous.Run.Status);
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
        Assert.NotEqual(firstRun.RunId, retry.RunId);
        Assert.NotEqual(firstRun.Input.SessionId, retry.Input.SessionId);
        await WaitForRunProcessingAsync(retry);

        await log.AppendAsync(
            CompletedCallback(retry, "workflow-provisioning-retry-completed", "agent/retry", "sha-retry"),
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
            value => value.Run.Status == RunStatuses.Succeeded,
            "Orchestrator to settle the retried Run",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");

        Assert.Equal(RunStatuses.Failed, previous.Run.Status);
        Assert.Equal(RunStatuses.Succeeded, current.Run.Status);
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
        Assert.NotEqual(firstRun.RunId, retry.RunId);
        Assert.NotEqual(firstRun.Input.SessionId, retry.Input.SessionId);
        await WaitForRunProcessingAsync(retry);

        await log.AppendAsync(
            CompletedCallback(retry, "workflow-container-start-retry-completed", "agent/retry", "sha-retry"),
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
            value => value.Run.Status == RunStatuses.Succeeded,
            "Orchestrator to settle the retried Run",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");

        Assert.Equal(RunStatuses.Failed, previous.Run.Status);
        Assert.Equal(RunStatuses.Succeeded, current.Run.Status);
        Assert.Equal(2, _provisioner.Plans.Count);
    }

    [Fact]
    public async Task A_failed_run_retries_with_a_fresh_session_and_the_retry_can_complete()
    {
        const long itemNumber = 202;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var firstRun = await StartRunAsync(itemNumber);

        await log.AppendAsync(FailedCallback(firstRun, "workflow-retry-failure-1"), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Orchestrator to schedule one retry",
            events => $"RunScheduled count for item {itemNumber}: {events.Length}");

        var retry = scheduled[1];
        Assert.NotEqual(firstRun.RunId, retry.RunId);
        Assert.NotEqual(firstRun.Input.SessionId, retry.Input.SessionId);
        Assert.Null(retry.Input.ResumeRunId);
        await WaitForRunProcessingAsync(retry);

        await log.AppendAsync(
            CompletedCallback(retry, "workflow-retry-completed-2", "agent/retry-2", "sha-2"),
            CancellationToken.None);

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
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");
        var retryState = await EventuallyAsync(
            () => ReadStateAsync(state, retry.RunId!.Value),
            value => value.Run.Status == RunStatuses.Succeeded,
            "Orchestrator to complete the retried Run",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");

        // the retry succeeded but reported no PR — the incomplete-delivery park (T3)
        Assert.Equal(WorkflowStatuses.WaitingForHuman, retryState.Workflow.Status);
        Assert.Equal(2, _provisioner.Plans.Count);
    }

    [Fact]
    public async Task A_run_failure_retry_limit_parks_the_workflow_without_scheduling_another_run()
    {
        const long itemNumber = 203;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var runs = new List<RunScheduled> { await StartRunAsync(itemNumber) };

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
                && value.Workflow.Status == WorkflowStatuses.WaitingForHuman,
            "Orchestrator to park the Workflow after exhausting retries",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");

        var scheduledRuns = (await _fx.AppendedAsync()).OfType<RunScheduled>()
            .Count(e => e.Input.ItemNumber == itemNumber);
        Assert.Equal(3, scheduledRuns);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, finalState.Workflow.Status);
        Assert.Contains(await _fx.AppendedAsync(),
            e => e is PublishComment notification
                && notification.EntityNumber == itemNumber
                && notification.Body.Contains("failed after 3 attempts", StringComparison.Ordinal));
    }

    private async Task<RunScheduled> StartRunAsync(long itemNumber)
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
    public async Task Escalation_parks_the_workflow_and_resume_starts_a_fresh_run_without_accepting_a_stale_callback()
    {
        const long itemNumber = 204;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var firstRun = await StartRunAsync(itemNumber);

        await log.AppendAsync(new AgentCallback
        {
            RunId = firstRun.RunId,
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
                    commentUrl = "https://github.com/workflow-tests/fixture/issues/204#issuecomment-1",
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
                && value.Workflow.Status == WorkflowStatuses.WaitingForHuman,
            "Run Worker and Orchestrator to stop and park the escalated Run",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");

        Assert.Single(_provisioner.StoppedContainers);
        // the escalation publishes NOTHING (T4): the agent's own gh comment is the
        // user-visible content — the control plane only parks and stops
        Assert.DoesNotContain(await _fx.AppendedAsync(), e => e is PublishComment);

        await log.AppendAsync(Command(itemNumber, command: "/resume",
            commentId: itemNumber + 1000, text: "the answer"), CancellationToken.None);

        var scheduled = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Orchestrator to resume the parked Workflow with a new Run",
            events => $"RunScheduled count: {events.Length}");

        var resumedRun = scheduled[1];
        Assert.NotEqual(firstRun.RunId, resumedRun.RunId);
        // the azh-worker profile continues its pi session across the handoff (the config
        // plane's profile_resume_session): the resumed Run inherits the session id and names
        // the session home's tree via ResumeRunId
        Assert.Equal(firstRun.Input.SessionId, resumedRun.Input.SessionId);
        Assert.Equal(firstRun.RunId, resumedRun.Input.ResumeRunId);
        Assert.Equal("the answer", resumedRun.Input.Command); // the reply reaches the Run input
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

        var previous = await ReadStateAsync(state, firstRun.RunId!.Value);
        Assert.Equal(RunStatuses.Cancelled, previous.Run.Status);
        Assert.DoesNotContain(await _fx.AppendedAsync(),
            e => e is RunCompleted { RunId: var runId } && runId == firstRun.RunId);
    }

    /// <summary>
    /// The acceptance scenario (issue 40 / proposal §9) with the approval gate on:
    /// start → clarify → resume → spec → decision park → resume → implement → PR →
    /// delivered — every Run on the azh-worker profile, the continuation Runs reopening
    /// the SAME pi session (the anchor stays the first Run's tree).
    /// </summary>
    [Fact]
    public async Task The_worker_loop_runs_to_delivery_on_the_azh_worker_profile_with_session_continuation()
    {
        const long itemNumber = 214;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        // /start — the worker clarifies and hands off
        await log.AppendAsync(Command(itemNumber), CancellationToken.None);

        var clarifyRuns = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 1,
            "Orchestrator to schedule the clarify Run",
            events => $"RunScheduled count: {events.Length}");
        var clarify = Assert.Single(clarifyRuns);
        Assert.Equal("azh-worker", clarify.Input.Profile);
        await WaitForRunProcessingAsync(clarify);
        Assert.Equal("agent-azh-worker:latest", Assert.Single(_provisioner.Plans).Image);

        await log.AppendAsync(ToolCallback(clarify, "worker-loop-clarify", "request_clarification",
            new { commentUrl = "https://github.com/workflow-tests/fixture/issues/214#issuecomment-1" }),
            CancellationToken.None);

        await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunStopRequested>()
                .Count(e => e.RunId == clarify.RunId),
            count => count == 1,
            "Orchestrator to stop the escalated clarify Run",
            count => $"RunStopRequested count: {count}");
        var parked = await EventuallyAsync(
            () => ReadStateAsync(state, clarify.RunId!.Value),
            value => value.Run.Status == RunStatuses.Cancelled
                && value.Workflow.Status == WorkflowStatuses.WaitingForHuman,
            "the clarify handoff to park the Workflow",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");

        // /resume — the reply text reaches a new Run that CONTINUES the session
        await log.AppendAsync(Command(itemNumber, command: "/resume",
            commentId: itemNumber + 1100, text: "the answer"), CancellationToken.None);
        var specRuns = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 2,
            "Orchestrator to schedule the spec Run on /resume",
            events => $"RunScheduled count: {events.Length}");
        var spec = specRuns[1];
        Assert.Equal("the answer", spec.Input.Command);
        Assert.Equal(clarify.Input.SessionId, spec.Input.SessionId);
        Assert.Equal(clarify.RunId, spec.Input.ResumeRunId); // the anchor is the session home
        await WaitForRunProcessingAsync(spec);

        // the spec comment is the agent's own gh write (fake-GitHub content — test setup);
        // the decision gate is a pure park signal carrying the posted comment's URL
        await log.AppendAsync(ToolCallback(spec, "worker-loop-decision", "request_decision",
            new { commentUrl = "https://github.com/workflow-tests/fixture/issues/214#issuecomment-2" }), CancellationToken.None);

        await EventuallyAsync(
            () => ReadStateAsync(state, spec.RunId!.Value),
            value => value.Workflow.Status == WorkflowStatuses.WaitingForHuman
                && value.Run.Status == RunStatuses.Cancelled,
            "the decision handoff to park the Workflow again (the stopped Run settles)",
            value => $"Workflow={value.Workflow.Status}, Run={value.Run.Status}");

        // /resume — the approval releases the implement Run: the SAME session home
        await log.AppendAsync(Command(itemNumber, command: "/resume",
            commentId: itemNumber + 1200, text: "approved"), CancellationToken.None);
        var implementRuns = await EventuallyAsync(
            async () => (await _fx.AppendedAsync()).OfType<RunScheduled>()
                .Where(e => e.Input.ItemNumber == itemNumber).ToArray(),
            events => events.Length == 3,
            "Orchestrator to schedule the implement Run on /resume",
            events => $"RunScheduled count: {events.Length}");
        var implement = implementRuns[2];
        Assert.Equal("approved", implement.Input.Command);
        Assert.Equal(clarify.Input.SessionId, implement.Input.SessionId);
        Assert.Equal(clarify.RunId, implement.Input.ResumeRunId);
        await WaitForRunProcessingAsync(implement);

        // implement: report the PR the agent created itself (the fake GitHub has it pre-created
        // by test setup — agent-direct writes are faked at the fake, never driven through gh),
        // push the branch (git facts), complete — delivered
        _github.PreCreatePullRequest(itemNumber, $"https://github.com/workflow-tests/fixture/pull/{itemNumber}");
        await log.AppendAsync(ToolCallback(implement, "worker-loop-pr", "report_pr_creation",
            new { prUrl = $"https://github.com/workflow-tests/fixture/pull/{itemNumber}" }), CancellationToken.None);
        await log.AppendAsync(
            CompletedCallback(implement, "worker-loop-completed", "agent/214-slice", "sha214"),
            CancellationToken.None);

        var delivered = await EventuallyAsync(
            () => ReadWorkflowAsync(state, parked.Workflow.Id),
            value => value.Status == WorkflowStatuses.Delivered,
            "the reported PR to deliver the Workflow at run completion",
            value => $"Workflow={value.Status}");
        Assert.Equal("agent/214-slice", delivered.AgentBranch);
        Assert.Equal("sha214", delivered.HeadSha);
        Assert.Equal<long?>(itemNumber, delivered.HeadPrNumber); // the reported PR is the head PR
    }

    /// <summary>
    /// The agent's direct PR creation, scripted end to end through the real consumers: a
    /// foreign-repo report is dropped, the workflow's own PR is recorded, and the Run that
    /// reported it delivers at completion — the recorded head PR (215) is the delivery fact.
    /// </summary>
    [Fact]
    public async Task A_reported_pr_is_the_head_pr_and_its_run_delivers()
    {
        const long itemNumber = 215;
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();

        var run = await StartRunAsync(itemNumber);

        // the agent's direct PR creation, scripted: a foreign-repo report is dropped, the
        // workflow's own PR is recorded
        await log.AppendAsync(ToolCallback(run, "pr-report-foreign", "report_pr_creation",
            new { prUrl = "https://github.com/other/repo/pull/77" }), CancellationToken.None);
        await log.AppendAsync(ToolCallback(run, "pr-report-mine", "report_pr_creation",
            new { prUrl = "https://github.com/workflow-tests/fixture/pull/215" }), CancellationToken.None);

        var reported = await EventuallyAsync(
            () => ReadStateAsync(state, run.RunId!.Value),
            value => value.Workflow.HeadPrNumber == 215,
            "Orchestrator to record the reported PR as the workflow's head PR",
            value => $"HeadPrNumber={value.Workflow.HeadPrNumber}");
        Assert.Equal(WorkflowStatuses.Working, reported.Workflow.Status); // the report alone delivers nothing

        // the reported Run completes — the delivery flips with the recorded head PR
        await log.AppendAsync(
            CompletedCallback(run, "pr-report-completed", "agent/215-slice", "sha215"),
            CancellationToken.None);

        var delivered = await EventuallyAsync(
            () => ReadStateAsync(state, run.RunId!.Value),
            value => value.Workflow.Status == WorkflowStatuses.Delivered,
            "the run that reported the PR to deliver the Workflow",
            value => $"Workflow={value.Workflow.Status}");
        Assert.Equal<long?>(215, delivered.Workflow.HeadPrNumber); // the reported PR is the head source of truth
    }

    [Fact]
    public async Task A_callback_with_a_mismatched_session_is_ignored_while_the_run_is_active()
    {
        const long itemNumber = 206;
        const string eventId = "workflow-mismatched-session-callback";
        var log = _host!.Services.GetRequiredService<IEventLog>();
        var state = _host.Services.GetRequiredService<IOrchestrationState>();
        var run = await StartRunAsync(itemNumber);
        var runId = run.RunId!.Value;

        // the run is active: RunProcessing observed, the registry row in flight
        await EventuallyAsync(
            () => ReadStateAsync(state, runId),
            value => value.Run.Status == RunStatuses.Processing,
            "Orchestrator to observe RunProcessing",
            value => $"Run={value.Run.Status}");

        await log.AppendAsync(new AgentCallback
        {
            RunId = run.RunId,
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
        var run = await StartRunAsync(itemNumber);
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
            value => value.Run.Status == RunStatuses.Succeeded,
            "Orchestrator to process the single RunCompleted event",
            value => $"Run={value.Run.Status}, Workflow={value.Workflow.Status}");
        Assert.Empty(await _host.Services.GetRequiredService<RunRegistryStore>()
            .LoadUnfinishedAsync());
        Assert.Single(await _fx.AppendedAsync(),
            e => e is RunCompleted completed && completed.RunId == runId);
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

    private static AgentCallback ToolCallback(RunScheduled run, string eventId, string toolName, object args) => new()
    {
        RunId = run.RunId,
        WorkflowId = run.WorkflowId,
        Route = "tool",
        EventId = eventId,
        Body = JsonSerializer.Serialize(new
        {
            sessionId = run.Input.SessionId,
            eventId,
            toolName,
            args,
        }),
    };

    private static AgentCallback FailedCallback(RunScheduled run, string eventId) => new()
    {
        RunId = run.RunId,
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
        WorkflowId = run.WorkflowId,
        Route = "completed",
        EventId = eventId,
        Body = JsonSerializer.Serialize(new
        {
            sessionId = run.Input.SessionId,
            result = new { branch, commitSha },
        }),
    };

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

    private async Task<int> ProcessedPublishCommentCountAsync()
    {
        await using var command = _fx.DataSource.CreateCommand(
            "SELECT COUNT(*) FROM events WHERE type = 'PublishComment' AND processed_at IS NOT NULL");
        return (int)(long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<(WorkflowRow Workflow, RunRow Run)> ReadStateAsync(
        IOrchestrationState state, long runId)
    {
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        var run = await state.GetRunAsync(runId, uow, CancellationToken.None);
        var workflow = await state.GetWorkflowAsync(run.WorkflowId, uow, CancellationToken.None);
        return (workflow, run);
    }

    private async Task<WorkflowRow> ReadWorkflowAsync(IOrchestrationState state, Guid workflowId)
    {
        await using var uow = await state.Factory.BeginAsync(null, CancellationToken.None);
        return await state.GetWorkflowAsync(workflowId, uow, CancellationToken.None);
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

    /// <summary>
    /// The fake GitHub the Publisher writes through — labels and system notifications only
    /// (T3). The agent's direct writes (the PR it creates itself) are faked at this fake's
    /// level: test setup pre-creates the PR here and the stub reports its URL; no gh runs.
    /// </summary>
    private sealed class RecordingGithubWriteApi : IGithubWriteApi
    {
        public ConcurrentQueue<PublishComment> Comments { get; } = new();
        public ConcurrentQueue<PublishLabel> Labels { get; } = new();

        /// <summary>The PRs that exist on the fake GitHub — pre-created by test setup.</summary>
        public List<long> ExistingPullRequests { get; } = [];

        public void PreCreatePullRequest(long prNumber, string prUrl)
        {
            ExistingPullRequests.Add(prNumber);
        }

        public Task<long> CreateCommentAsync(PublishComment evt, CancellationToken ct)
        {
            Comments.Enqueue(evt);
            return Task.FromResult(123L);
        }

        public Task<long> SetLabelAsync(PublishLabel evt, CancellationToken ct)
        {
            Labels.Enqueue(evt);
            return Task.FromResult(0L);
        }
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
            string container, TimeSpan timeout, TimeSpan pollInterval, CancellationToken cancellationToken) =>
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

        public Task EnsureNetworkAsync(string network, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
