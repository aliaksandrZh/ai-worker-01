using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Events.Postgres;
using PiAgent.RunWorker;
using PiAgent.RunWorker.Incus;
using PiAgent.Tests.Postgres;
using PiAgent.RunWorker.Docker;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The run worker's input contract (docs/run-worker.md "Run input (pointers v2)"):
/// input.json v2 in the run tree, the entry-facing pointer subset in ContainerPlan.env,
/// and the completed callback's git facts carried into RunCompleted.
/// </summary>
[Collection("PostgresLog")]
public sealed class RunWorkerConsumerTests : IAsyncLifetime
{
    private readonly PostgresFixture _fx;
    private readonly EventQueueStore _log;

    public Task InitializeAsync()
    {
        return ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>Clean slate plus the durable-registry schema and the FK parent for run 7 —
    /// provisioning now inserts a run_container row.</summary>
    private async Task ResetAsync()
    {
        await _fx.ResetAsync();
        await RunContainerSchema.ResetAsync(_fx);
    }

    private readonly RecordingProvisioner _docker = new();
    private readonly RunRegistryStore _store;
    private readonly string _workspace;
    private readonly RunWorkerConsumer _consumer;

    public RunWorkerConsumerTests(PostgresFixture fx)
    {
        _fx = fx;
        _log = fx.Log;
        _workspace = Path.Combine(Path.GetTempPath(), "pi-runworker-tests", Guid.NewGuid().ToString("N"));
        _store = RunContainerSchema.Store(fx);
        // the direct posture: the VM manager seam no-ops, behavior unchanged
        _consumer = new RunWorkerConsumer(
            new StaticProvisionerSource(_docker), _log, _log, _store, NullWorkflowVmManager.Instance,
            new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.Group()),
            new FixedOptionsMonitor<BridgeOptions>(TestBridgeSettings.Group()),
            Options.Create(TestRunWorkerSettings.Env(o => o.WorkspaceRoot = _workspace)),
            Options.Create(new IncusOptions()),
            NullLogger<RunWorkerConsumer>.Instance);
    }

    /// <summary>A consumer over explicit provisioning paths (the secret/bind test variants).</summary>
    private RunWorkerConsumer ConsumerWith(
        string? secretsDir = null, string? secretsHostDir = null,
        string? workspaceHostRoot = null, string? stubBehavior = null, IWorkflowVmManager? vmManager = null) =>
        new(new StaticProvisionerSource(_docker), _log, _log, _store, vmManager ?? NullWorkflowVmManager.Instance,
            new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.Group()),
            new FixedOptionsMonitor<BridgeOptions>(TestBridgeSettings.Group()),
            Options.Create(TestRunWorkerSettings.Env(o =>
            {
                o.WorkspaceRoot = _workspace;
                o.SecretsDir = secretsDir ?? "";
                o.SecretsHostDir = secretsHostDir ?? "";
                o.WorkspaceHostRoot = workspaceHostRoot ?? "";
                if (stubBehavior is not null) o.StubBehavior = stubBehavior;
            })),
            Options.Create(new IncusOptions()),
            NullLogger<RunWorkerConsumer>.Instance);

    private static RunInput StubInput() => new RunInput
    {
        Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = null,
        Command = "/start", Profile = "stub",
        AgentBranch = null, DefaultBranch = "main", ReviewHeadSha = null,
    };

    private async Task StartRunAsync(RunInput input, long runId = 7,
        IReadOnlyList<string>? secrets = null)
    {
        // the durable registry reads the run facts back from orch_run — seed it with the
        // same input the Orchestrator would have written at run_scheduled
        await RunContainerSchema.SeedRunAsync(_fx, runId,
            input: JsonSerializer.Serialize(input, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        await _consumer.HandleAsync(new RunScheduled { RunId = runId, WorkflowId = TestWorkflowIds.Two, Input = input, Secrets = secrets },
            attempt: 1, causationId: 0, CancellationToken.None);
    }

    [Fact]
    public async Task A_guid_run_provisions_the_whole_tree_container_and_env_by_the_guid()
    {
        // ADR-0009: every on-disk and container identity keys on the Run GUID — the numeric
        // run id stays an event-ordering key and names nothing on disk
        var guid = "0a1b2c3d4e5f60718293a4b5c6d7e8f9";
        await StartRunAsync(StubInput() with { RunGuid = guid });

        var plan = _docker.LastPlan!;
        Assert.True(Directory.Exists(Path.Combine(_workspace, $"run-{guid}", "workspace")));
        Assert.True(File.Exists(Path.Combine(_workspace, $"run-{guid}", "input.json")));
        Assert.Equal($"pi-session-{guid}", plan.Name);
        Assert.Equal(guid, plan.Labels["pi.run.id"]);
        Assert.Contains($"{_workspace}/run-{guid}/workspace:/workspace", plan.Binds);
        Assert.Contains($"{_workspace}/run-{guid}/session:/session", plan.Binds);
        Assert.Contains($"{_workspace}/run-{guid}/logs:/logs", plan.Binds);
        Assert.Contains($"{_workspace}/run-{guid}/spool:/spool", plan.Binds);
        Assert.Contains($"{_workspace}/run-{guid}/input.json:/run/input.json:ro", plan.Binds);
        Assert.Contains($"PI_RUN_ID={guid}", plan.Env);
        // no run bind is keyed by the numeric id anymore
        Assert.DoesNotContain(plan.Binds, b => b.Contains("/run-7/"));
    }

    [Fact]
    public async Task Scheduled_run_writes_input_json_v2_and_exports_the_pointer_env()
    {
        await StartRunAsync(StubInput());

        var inputJson = await File.ReadAllTextAsync(Path.Combine(_workspace, "run-7", "input.json"));
        using var doc = JsonDocument.Parse(inputJson);
        Assert.Equal("stub", doc.RootElement.GetProperty("profile").GetString());
        Assert.Equal("main", doc.RootElement.GetProperty("defaultBranch").GetString());
        Assert.True(doc.RootElement.TryGetProperty("agentBranch", out var agentBranch)
            && agentBranch.ValueKind == JsonValueKind.Null);
        Assert.True(doc.RootElement.TryGetProperty("reviewHeadSha", out var pin)
            && pin.ValueKind == JsonValueKind.Null);

        var env = _docker.LastPlan!.Env;
        Assert.Contains("GIT_CLONE_REPO=o/r", env);
        Assert.Contains("GIT_CLONE_BRANCH=main", env);
        // rows without a SessionId stay bootable: the run id is the legacy session identity
        Assert.Contains("PI_SESSION_ID=7", env);
        // the default branch as its own pointer: the reviewer entry derives the review base itself
        Assert.Contains("GIT_DEFAULT_BRANCH=main", env);
        Assert.DoesNotContain(env, e => e.StartsWith("REVIEW_HEAD_SHA="));
        Assert.DoesNotContain(env, e => e.StartsWith("REVIEW_PR_NUMBER="));
        Assert.DoesNotContain(env, e => e.StartsWith("REVIEW_BASE_SHA=")); // the review base is derived, never exported
    }

    [Fact]
    public async Task A_legacy_row_keeps_the_numeric_identity_everywhere()
    {
        // pre-guid rows deserialize RunGuid null — the numeric run id stays the provisioning
        // key (ADR-0009 fallback): tree, container, label and PI_RUN_ID agree on it
        await StartRunAsync(StubInput());

        var plan = _docker.LastPlan!;
        Assert.Equal("pi-session-7", plan.Name);
        Assert.Equal("7", plan.Labels["pi.run.id"]);
        Assert.Contains("PI_RUN_ID=7", plan.Env);
        Assert.Contains($"{_workspace}/run-7/workspace:/workspace", plan.Binds);
    }

    [Fact]
    public async Task A_session_continuation_run_mounts_the_previous_run_trees_session_dir()
    {
        // provisioning must create the previous run tree's session dir before binding it
        var prevDir = RunTree.Ensure(_workspace, runId: 5, containerUserId: 0,
            StubInput() with { SessionId = "old-session" });
        Assert.True(Directory.Exists(Path.Combine(prevDir, "session")));

        await StartRunAsync(StubInput() with
        {
            SessionId = "old-session", // the inherited id (the Orchestrator clones it)
            ResumeRunId = 5,
        });

        Assert.Contains($"{_workspace}/run-5/session:/session", _docker.LastPlan!.Binds);
        Assert.DoesNotContain(_docker.LastPlan.Binds, b => b.StartsWith($"{_workspace}/run-7/session:"));
        Assert.Contains($"{_workspace}/run-7/workspace:/workspace", _docker.LastPlan.Binds); // workspace stays its own tree
        Assert.Contains("PI_SESSION_ID=old-session", _docker.LastPlan.Env);
    }

    [Fact]
    public async Task A_session_continuation_run_mounts_the_session_home_by_its_guid_tree()
    {
        // ADR-0009: the home tree's provisioning name travels in the input (ResumeRunGuid);
        // later hops inherit the SAME home, so the mount stays fixed across the chain
        var homeGuid = "1a2b3c4d5e6f708192a3b4c5d6e7f809";
        var ownGuid = "9f8e7d6c5b4a39281706f5e4d3c2b1a0";
        var homeDir = RunTree.Ensure(_workspace, runId: 5, containerUserId: 0,
            StubInput() with { RunGuid = homeGuid, SessionId = "old-session" });
        Assert.True(Directory.Exists(Path.Combine(homeDir, "session")));

        await StartRunAsync(StubInput() with
        {
            SessionId = "old-session",
            RunGuid = ownGuid,
            ResumeRunId = 5,
            ResumeRunGuid = homeGuid,
        });

        Assert.Contains($"{_workspace}/run-{homeGuid}/session:/session", _docker.LastPlan!.Binds);
        // the run's OWN tree is GUID-named and keeps every other mount
        Assert.Contains($"{_workspace}/run-{ownGuid}/workspace:/workspace", _docker.LastPlan.Binds);
        Assert.DoesNotContain(_docker.LastPlan.Binds, b => b.Contains("/run-7/"));
        Assert.Equal($"pi-session-{ownGuid}", _docker.LastPlan.Name);
    }

    [Fact]
    public async Task Profile_secrets_bind_read_only_into_the_agent_container()
    {
        var secretsDir = Path.Combine(_workspace, "secrets");
        Directory.CreateDirectory(secretsDir);
        await File.WriteAllTextAsync(Path.Combine(secretsDir, "github-write-pat.txt"), "token");
        var consumer = ConsumerWith(secretsDir: secretsDir, secretsHostDir: "/host/secrets",
            workspaceHostRoot: "/host/runs");

        await consumer.HandleAsync(
            new RunScheduled
            {
                RunId = 7,
                WorkflowId = TestWorkflowIds.Two,
                Input = StubInput(),
                Secrets = ["github-write-pat.txt"],
            },
            attempt: 1, causationId: 0, CancellationToken.None);

        var binds = _docker.LastPlan!.Binds;
        // the per-Run tree and the secret files mount by their HOST paths, the secret read-only
        Assert.Contains("/host/runs/run-7/workspace:/workspace", binds);
        Assert.Contains("/host/runs/run-7/logs:/logs", binds);
        Assert.Contains("/host/runs/run-7/input.json:/run/input.json:ro", binds);
        Assert.Contains("/host/secrets/github-write-pat.txt:/run/secrets/github-write-pat.txt:ro", binds);
        // secrets never enter env vars, images, or input.json — the mount is the only delivery
        Assert.DoesNotContain(_docker.LastPlan.Env, e => e.Contains("token"));
    }

    [Fact]
    public async Task A_missing_profile_secret_fails_the_run_before_the_container_exists()
    {
        var secretsDir = Path.Combine(_workspace, "secrets-missing");
        Directory.CreateDirectory(secretsDir); // no github-write-pat.txt inside
        var consumer = ConsumerWith(secretsDir: secretsDir, secretsHostDir: "/host/secrets");

        await consumer.HandleAsync(
            new RunScheduled
            {
                RunId = 7,
                WorkflowId = TestWorkflowIds.Two,
                Input = StubInput(),
                Secrets = ["github-write-pat.txt"],
            },
            attempt: 1, causationId: 0, CancellationToken.None);

        var failed = Assert.Single((await _fx.AppendedAsync()).OfType<RunFailed>());
        Assert.Contains("secret_missing", failed.Cause);
        Assert.Contains("github-write-pat.txt", failed.Cause);
        Assert.Equal(TestWorkflowIds.Two, failed.WorkflowId);
        Assert.Equal(7, failed.RunId);
        Assert.Null(_docker.LastPlan);      // fail closed: nothing was provisioned
        Assert.Empty(await _store.LoadUnfinishedAsync()); // nothing in flight
    }

    [Fact]
    public async Task A_missing_profile_image_fails_the_run_quietly_before_provisioning()
    {
        _docker.ImageExists = false;

        await StartRunAsync(StubInput() with { Profile = "testing" });

        var failed = Assert.Single((await _fx.AppendedAsync()).OfType<RunFailed>());
        Assert.StartsWith("image missing for profile testing:", failed.Cause);
        Assert.Contains("agent-testing:latest", failed.Cause);
        Assert.Null(_docker.LastPlan);              // no container was created
        Assert.Empty(await _store.LoadUnfinishedAsync());           // nothing left in flight
        Assert.DoesNotContain(await _fx.AppendedAsync(), e => e is RunProcessing);
        Assert.Equal("agent-testing:latest", _docker.LastCheckedImage);
    }

    [Fact]
    public async Task The_stub_behavior_lever_rides_the_entry_env()
    {
        var consumer = ConsumerWith(stubBehavior: "no_completion");

        await consumer.HandleAsync(
            new RunScheduled { RunId = 7, WorkflowId = TestWorkflowIds.Two, Input = StubInput() with { Profile = "stub" } },
            attempt: 1, causationId: 0, CancellationToken.None);

        Assert.Contains("STUB_BEHAVIOR=no_completion", _docker.LastPlan!.Env);
    }

    [Fact]
    public async Task Fix_round_clones_the_agent_branch()
    {
        var input = StubInput() with
        {
            Profile = "azh-worker",
            Command = "implement",
            AgentBranch = "ai/task-9",
        };
        await StartRunAsync(input);

        Assert.Contains("GIT_CLONE_BRANCH=ai/task-9", _docker.LastPlan!.Env);
        Assert.Contains("GIT_CLONE_REPO=o/r", _docker.LastPlan.Env);
        Assert.DoesNotContain(_docker.LastPlan.Env, e => e.StartsWith("REVIEW_"));
    }

    [Fact]
    public async Task Review_run_carries_its_pins_in_the_entry_env()
    {
        var input = StubInput() with
        {
            Profile = "azh-worker",
            Command = "review",
            PrNumber = 12,
            ReviewHeadSha = "cafe01",
        };
        await StartRunAsync(input);

        var env = _docker.LastPlan!.Env;
        Assert.Contains("REVIEW_HEAD_SHA=cafe01", env);
        Assert.Contains("REVIEW_PR_NUMBER=12", env);
        Assert.Contains("GIT_CLONE_REPO=o/r", env);
        // the reviewer derives the base itself: the default branch travels, a base SHA never does
        Assert.Contains("GIT_DEFAULT_BRANCH=main", env);
        Assert.DoesNotContain(env, e => e.StartsWith("REVIEW_BASE_SHA="));
    }

    [Fact]
    public async Task The_session_id_rides_the_entry_env()
    {
        await StartRunAsync(StubInput() with { SessionId = "abc123" });

        Assert.Contains("PI_SESSION_ID=abc123", _docker.LastPlan!.Env);
    }

    [Fact]
    public async Task A_callback_from_another_session_is_skipped_entirely()
    {
        // the stale-spool scenario (the "Instance-scoped callbacks" fix): a
        // previous DB lifetime's terminal must not settle the fresh run
        await StartRunAsync(StubInput() with { SessionId = "fresh" });

        await _consumer.HandleAsync(new AgentCallback
        {
            RunId = 7,
            Route = "completed",
            Body = """{"sessionId":"stale","result":{"branch":"old","commitSha":"dead"}}""",
        },
            attempt: 1, causationId: 0, CancellationToken.None);

        Assert.DoesNotContain(await _fx.AppendedAsync(),
            e => e is RunCompleted or RunCancelled or RunFailed); // nothing settled
        var unfinished = await _store.LoadUnfinishedAsync();
        Assert.Contains(unfinished, e => e.RunId == 7); // the run stays in flight
    }

    [Fact]
    public async Task A_callback_from_the_current_session_settles_normally()
    {
        await StartRunAsync(StubInput() with { SessionId = "fresh" });

        await _consumer.HandleAsync(new AgentCallback
        {
            RunId = 7,
            Route = "completed",
            Body = """{"sessionId":"fresh","result":{"branch":"ai/task-1","commitSha":"c0ffee"}}""",
        },
            attempt: 1, causationId: 0, CancellationToken.None);

        var completed = Assert.Single((await _fx.AppendedAsync()).OfType<RunCompleted>());
        Assert.Equal("ai/task-1", completed.Branch);
        Assert.Equal(TestWorkflowIds.Two, completed.WorkflowId);
        Assert.Equal(7, completed.RunId);
    }

    [Fact]
    public async Task A_callback_without_a_sessionId_is_skipped_too()
    {
        // strict guard: after the session-id rollout a session-less body has no legitimate
        // sender — pre-fix spool entries included
        await StartRunAsync(StubInput() with { SessionId = "fresh" });

        await _consumer.HandleAsync(new AgentCallback
        {
            RunId = 7,
            Route = "completed",
            Body = """{"result":{"branch":"ai/task-1","commitSha":"c0ffee"}}""",
        },
            attempt: 1, causationId: 0, CancellationToken.None);

        Assert.DoesNotContain(await _fx.AppendedAsync(), e => e is RunCompleted);
        Assert.Contains(await _store.LoadUnfinishedAsync(), e => e.RunId == 7);
    }

    [Fact]
    public async Task Completed_callback_git_facts_become_RunCompleted_pointers()
    {
        await StartRunAsync(StubInput());

        await _consumer.HandleAsync(
            new AgentCallback
            {
                RunId = 7,
                Route = "completed",
                Body = """{"result":{"branch":"ai/task-1","commitSha":"c0ffee"}}""",
            },
            attempt: 1, causationId: 0, CancellationToken.None);

        var completed = Assert.Single((await _fx.AppendedAsync()).OfType<RunCompleted>());
        Assert.Equal("ai/task-1", completed.Branch);
        Assert.Equal("c0ffee", completed.CommitSha);
    }

    [Fact]
    public async Task Completed_callback_without_git_facts_still_settles_the_run()
    {
        await StartRunAsync(StubInput());

        await _consumer.HandleAsync(new AgentCallback { RunId = 7, Route = "completed", Body = null },
            attempt: 1, causationId: 0, CancellationToken.None);

        var completed = Assert.Single((await _fx.AppendedAsync()).OfType<RunCompleted>());
        Assert.Null(completed.Branch);
        Assert.Null(completed.CommitSha);
    }
}
