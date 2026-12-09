using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Events.Postgres;
using PiAgent.RunWorker;
using PiAgent.RunWorker.Incus;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The Incus VM's lifecycle on the consumer seam (ADR-0010, ticket #84): created on the
/// workflow's first `run_scheduled`, stopped when a Run settles, started again on the
/// workflow's next Run, destroyed on workflow close/cancel, orphans reaped at startup —
/// over a fake VM provisioner plus the fake container provisioner; the run registry
/// records the VM name and daemon port throughout.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowVmLifecycleTests : IAsyncLifetime
{
    private readonly PostgresFixture _fx;
    private readonly EventQueueStore _log;
    private readonly RunRegistryStore _store;
    private readonly FakeVmProvisioner _vm = new();
    private readonly FakeVmDaemonProbe _probe = new();
    private readonly RecordingProvisioner _docker = new();
    private readonly string _workspace;
    private readonly WorkflowVmManager _manager;
    private readonly RunWorkerConsumer _consumer;

    public WorkflowVmLifecycleTests(PostgresFixture fx)
    {
        _fx = fx;
        _log = fx.Log;
        _store = RunContainerSchema.Store(fx);
        _workspace = Path.Combine(Path.GetTempPath(), "pi-vm-lifecycle-tests", Guid.NewGuid().ToString("N"));
        var incusOptions = Options.Create(TestIncus.Options());
        var envOptions = Options.Create(TestRunWorkerSettings.Env(o =>
        {
            o.SecretsHostDir = "/host/secrets";
            o.WorkspaceRoot = _workspace;
        }));
        var runOptions = new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.Group());
        _manager = new WorkflowVmManager(
            _vm, _probe, _store, incusOptions, envOptions, runOptions, NullLogger<WorkflowVmManager>.Instance);
        _consumer = new RunWorkerConsumer(
            new StaticProvisionerSource(_docker), _log, _log, _store, _manager, runOptions,
            new FixedOptionsMonitor<BridgeOptions>(TestBridgeSettings.Group()), envOptions, incusOptions,
            NullLogger<RunWorkerConsumer>.Instance);
    }

    public Task InitializeAsync() => _fx.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private static RunInput StubInput() => new RunInput
    {
        Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = null,
        Command = "/start", Profile = "stub",
        AgentBranch = null, DefaultBranch = "main", ReviewHeadSha = null,
    };

    private async Task StartRunAsync(long runId, Guid? workflowId = null)
    {
        workflowId ??= TestWorkflowIds.Two;
        var input = StubInput();
        await RunContainerSchema.SeedRunAsync(_fx, runId,
            input: System.Text.Json.JsonSerializer.Serialize(input, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        await _consumer.HandleAsync(new RunScheduled { RunId = runId, WorkflowId = workflowId, Input = input },
            attempt: 1, causationId: 0, CancellationToken.None);
    }

    private string VmNameFor(Guid workflowId) => $"pi-vm-{workflowId:N}";

    [Fact]
    public async Task The_first_run_of_a_workflow_provisions_its_vm_and_records_it_in_the_registry()
    {
        await StartRunAsync(runId: 7);

        var plan = Assert.Single(_vm.CreatedPlans);
        var workflow = TestWorkflowIds.Two;
        Assert.Equal(VmNameFor(workflow), plan.Name); // the VM name keys on the Workflow GUID
        Assert.Equal("base-fingerprint", plan.ImageFingerprint);

        // the devices: the daemon NAT proxy (the daemon endpoint is tcp://{bridge}:{port} —
        // Incus VM proxies are NAT-only and never forward host-loopback), the VM's pinned
        // static address, and the host run-tree root + secrets at their existing absolute
        // paths (bind semantics stay byte-identical, ADR-0010)
        var registered = await _store.GetVmAsync(workflow);
        Assert.NotNull(registered);
        Assert.InRange(registered.Port, 23000, 23199);
        var proxy = Assert.IsType<VmProxyDevice>(plan.Devices.Single(d => d.Name == "docker-daemon"));
        Assert.Equal($"tcp:10.154.34.1:{registered.Port}", proxy.ListenAddress);
        Assert.Equal($"tcp:10.154.34.{10 + registered.Port % 245}:2375", proxy.ConnectAddress);
        var nic = Assert.IsType<VmNicDevice>(plan.Devices.Single(d => d.Name == "eth0"));
        Assert.Equal("incusbr0", nic.Parent);
        Assert.Equal($"10.154.34.{10 + registered.Port % 245}", nic.Ipv4Address);
        var runs = Assert.IsType<VmDiskDevice>(plan.Devices.Single(d => d.Name == "runs"));
        Assert.Equal(_workspace, runs.HostPath);
        Assert.Equal(_workspace, runs.VmPath); // the identical in-VM absolute path
        var secrets = Assert.IsType<VmDiskDevice>(plan.Devices.Single(d => d.Name == "secrets"));
        Assert.Equal("/host/secrets", secrets.HostPath);
        Assert.Equal("/host/secrets", secrets.VmPath);

        // the VM reports running and the registry agrees on name and port
        Assert.Equal("Running", _vm.StateOf(VmNameFor(workflow)));
        Assert.Equal(VmNameFor(workflow), registered.Name);
    }

    [Fact]
    public async Task The_vm_plan_s_limits_come_from_the_settings_file()
    {
        // tickets #100 + #120: an unbounded VM (no limits.* — the default-profile shape)
        // froze under a full solution build inside it; the provisioned plan pins the
        // resource shape from the settings file's Incus:VmCpu / Incus:VmMemory — the DTO
        // carries no code defaults (ADR-0011), so the file's values are what provisions
        var incus = IncusSettingsTests.Resolve("""
            {
              "VmCpu": 2,
              "VmMemory": "3GiB",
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
            """);

        var manager = new WorkflowVmManager(
            _vm, _probe, _store, Options.Create(incus),
            Options.Create(TestRunWorkerSettings.CommittedGroup()),
            new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.CommittedGroup()),
            NullLogger<WorkflowVmManager>.Instance);

        // the registry's VM row needs the workflow's parent row (the FK)
        await _fx.SeedCorrelationAsync(2, 7);
        await manager.EnsureRunningAsync(TestWorkflowIds.Two, CancellationToken.None);

        var plan = Assert.Single(_vm.CreatedPlans);
        Assert.Equal("2", plan.Config!["limits.cpu"]);
        Assert.Equal("3GiB", plan.Config!["limits.memory"]);
    }

    [Fact]
    public async Task The_workspace_root_s_ancestors_are_created_before_the_root()
    {
        // the files API's mkdir is single-level and answers 404 on a missing parent — and a
        // fresh VM carries none of the workspace root's ancestors (the disk devices carve
        // their own absolute paths, observed live during ticket #100's acceptance run), so
        // the ancestor chain is created explicitly before the owned root
        await _manager.EnsureWorkspaceAsync(TestWorkflowIds.Two, "run-7", CancellationToken.None);

        var paths = _vm.MkdirCalls.Select(c => c.Path).ToList();
        var root = "/var/lib/pi-agent/workspaces";
        var rootIndex = paths.IndexOf(root);
        Assert.True(rootIndex >= 0, $"workspace root {root} was not created: {string.Join(", ", paths)}");
        // every ancestor (single-level: /var, /var/lib, /var/lib/pi-agent) precedes the root
        Assert.Equal(new[] { "/var", "/var/lib", "/var/lib/pi-agent", root }, paths.Take(rootIndex + 1));
        // the ancestors are root-owned (no uid/gid headers); the owned root and the Run's
        // directory keep the container user's ownership
        Assert.All(paths.Take(rootIndex), p =>
            Assert.Null(_vm.MkdirCalls.First(c => c.Path == p).Uid));
        Assert.Equal(1000, _vm.MkdirCalls.First(c => c.Path == root).Uid);
        Assert.Equal(1000, _vm.MkdirCalls.Single(c => c.Path == $"{root}/run-7").Uid);
    }

    [Fact]
    public async Task Run_settlement_stops_the_vm_and_the_next_run_of_the_workflow_reuses_it()
    {
        await StartRunAsync(runId: 7);
        var registered = await _store.GetVmAsync(TestWorkflowIds.Two);

        await _consumer.HandleAsync(new AgentCallback { RunId = 7, Route = "completed", Body = null },
            attempt: 1, causationId: 0, CancellationToken.None);
        Assert.Single((await _fx.AppendedAsync()).OfType<RunCompleted>()); // the run settled
        Assert.Equal("Stopped", _vm.StateOf(registered!.Name));           // the VM went idle

        // the workflow's next run (a /resume or a fresh Run) starts the SAME VM again —
        // no second create, the registry row (and its daemon port) survives
        await StartRunAsync(runId: 8);
        var plan = Assert.Single(_vm.CreatedPlans); // still only the first create
        Assert.Equal(2, _vm.StartCalls.Count);
        Assert.Equal("Running", _vm.StateOf(plan.Name));
        Assert.Equal(registered, await _store.GetVmAsync(TestWorkflowIds.Two));
    }

    [Fact]
    public async Task A_run_stop_request_does_not_destroy_the_vm_the_release_beat_does()
    {
        // run_stop_requested is not workflow-terminal: escalation parking emits it too,
        // and that workflow continues on /resume — the VM and its Docker cache must survive.
        // The Orchestrator's workflow_vm_release_requested (right behind it on the stream,
        // after the run settles) is the destroy beat.
        await StartRunAsync(runId: 7);
        var registered = await _store.GetVmAsync(TestWorkflowIds.Two);

        await _consumer.HandleAsync(new RunStopRequested { RunId = 7, Owner = "o", Repo = "r", ItemNumber = 1, Reason = "cancelled" },
            attempt: 1, causationId: 0, CancellationToken.None);

        Assert.Single((await _fx.AppendedAsync()).OfType<RunCancelled>());
        Assert.Equal("Stopped", _vm.StateOf(registered!.Name)); // the park idle-stopped the VM (ticket #98)
        Assert.NotNull(await _store.GetVmAsync(TestWorkflowIds.Two)); // the registry row survives the park
        Assert.Empty(_vm.DeleteCalls);

        await _consumer.HandleAsync(new WorkflowVmReleaseRequested
            { Owner = "o", Repo = "r", ItemNumber = 1, WorkflowId = TestWorkflowIds.Two, Reason = "closed" },
            attempt: 1, causationId: 0, CancellationToken.None);

        Assert.Equal("gone", _vm.StateOf(registered.Name)); // the release destroyed it
        Assert.Null(await _store.GetVmAsync(TestWorkflowIds.Two));
        Assert.Contains(registered.Name, _vm.DeleteCalls);
    }

    [Fact]
    public async Task An_escalation_park_stops_the_vm_and_the_resume_starts_the_same_one()
    {
        // the Orchestrator parks the workflow for human input with a stop request and no
        // release (ticket #98): the run settles cancelled and the park stops the VM — the
        // registry row survives, and the SAME VM starts again on /resume, cache intact
        await StartRunAsync(runId: 7);
        var registered = await _store.GetVmAsync(TestWorkflowIds.Two);

        await _consumer.HandleAsync(new RunStopRequested { RunId = 7, Owner = "o", Repo = "r", ItemNumber = 1, Reason = "escalated" },
            attempt: 1, causationId: 0, CancellationToken.None);
        Assert.Equal("Stopped", _vm.StateOf(registered!.Name));

        await StartRunAsync(runId: 8);

        Assert.Single(_vm.CreatedPlans); // no re-provisioning — the VM and its cache survived
        Assert.Equal(2, _vm.StartCalls.Count);
        Assert.Equal(registered, await _store.GetVmAsync(TestWorkflowIds.Two));
    }

    [Fact]
    public async Task A_fail_closed_provisioning_park_stops_a_vm_left_from_an_earlier_run()
    {
        // ticket #98: exhausted provisioning retries park the workflow too — a Workflow
        // already carrying a VM from an earlier Run must not idle through that park. The
        // fail-closed secret beat runs before EnsureRunningAsync, so only the earlier VM
        // exists to stop (registry-guarded: a fresh Workflow is untouched).
        await StartRunAsync(runId: 7);
        var registered = await _store.GetVmAsync(TestWorkflowIds.Two);
        Assert.Equal("Running", _vm.StateOf(registered!.Name));

        var input = StubInput();
        await RunContainerSchema.SeedRunAsync(_fx, runId: 8,
            input: System.Text.Json.JsonSerializer.Serialize(input, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        await _consumer.HandleAsync(new RunScheduled
            { RunId = 8, WorkflowId = TestWorkflowIds.Two, Input = input, Secrets = ["invalid secret name"] },
            attempt: 1, causationId: 0, CancellationToken.None);

        Assert.Single((await _fx.AppendedAsync()).OfType<RunFailed>()); // the run failed closed
        Assert.Equal("Stopped", _vm.StateOf(registered.Name));          // the VM went idle
        Assert.Equal(registered, await _store.GetVmAsync(TestWorkflowIds.Two)); // the row survives /resume
        Assert.Empty(_vm.DeleteCalls);
    }

    [Fact]
    public async Task Workflow_close_with_no_in_flight_run_destroys_the_vm()
    {
        // the Orchestrator emits no stop request when the workflow has no active run —
        // the VM release is the beat the worker sees, and it destroys the VM
        await StartRunAsync(runId: 7);
        await _consumer.HandleAsync(new AgentCallback { RunId = 7, Route = "completed", Body = null },
            attempt: 1, causationId: 0, CancellationToken.None);
        var registered = await _store.GetVmAsync(TestWorkflowIds.Two);

        await _consumer.HandleAsync(new WorkflowVmReleaseRequested
            { Owner = "o", Repo = "r", ItemNumber = 1, WorkflowId = TestWorkflowIds.Two, Reason = "closed" },
            attempt: 1, causationId: 0, CancellationToken.None);

        Assert.Equal("gone", _vm.StateOf(registered!.Name));
        Assert.Null(await _store.GetVmAsync(TestWorkflowIds.Two));
    }

    [Fact]
    public async Task A_vm_release_processed_while_the_run_is_still_in_flight_waits_for_a_redelivery()
    {
        // the stop request is right ahead of the release on the same stream, but delivery
        // is at-least-once: a release processed before the run settles must not destroy
        // under the still-running container — the redelivered release finishes the job
        await StartRunAsync(runId: 7);
        var registered = await _store.GetVmAsync(TestWorkflowIds.Two);

        await _consumer.HandleAsync(new WorkflowVmReleaseRequested
            { Owner = "o", Repo = "r", ItemNumber = 1, WorkflowId = TestWorkflowIds.Two, Reason = "closed" },
            attempt: 1, causationId: 0, CancellationToken.None);

        Assert.Empty(_vm.DeleteCalls);              // nothing destroyed yet
        Assert.NotNull(await _store.GetVmAsync(TestWorkflowIds.Two)); // the registry row stays
        Assert.Equal("Running", _vm.StateOf(registered!.Name));

        // the stop request settles the run (the VM survives a plain stop)...
        await _consumer.HandleAsync(new RunStopRequested { RunId = 7, Owner = "o", Repo = "r", ItemNumber = 1, Reason = "cancelled" },
            attempt: 1, causationId: 0, CancellationToken.None);
        Assert.NotNull(await _store.GetVmAsync(TestWorkflowIds.Two));

        // ...and the redelivered release destroys the VM
        await _consumer.HandleAsync(new WorkflowVmReleaseRequested
            { Owner = "o", Repo = "r", ItemNumber = 1, WorkflowId = TestWorkflowIds.Two, Reason = "closed" },
            attempt: 2, causationId: 0, CancellationToken.None);
        Assert.Equal("gone", _vm.StateOf(registered.Name));
        Assert.Null(await _store.GetVmAsync(TestWorkflowIds.Two));
    }

    [Fact]
    public async Task A_crashed_provisioning_converges_on_the_next_run_without_a_duplicate_vm()
    {
        // crash between VM creation and the registry upsert: the VM exists but the
        // registry does not know it — the next Run re-attaches devices, starts it and
        // records it; the GUID-keyed name makes a duplicate impossible
        var workflow = TestWorkflowIds.Two;
        await _vm.CreateAsync(
            new VmPlan(VmNameFor(workflow), "base-fingerprint", []), CancellationToken.None);
        _vm.StartSucceeds = false;

        await StartRunAsync(runId: 7); // the crashed attempt: start fails, run fails

        Assert.Single((await _fx.AppendedAsync()).OfType<RunFailed>()); // the run failed loudly
        Assert.Null(await _store.GetVmAsync(workflow)); // nothing was recorded yet

        _vm.StartSucceeds = true;
        await _fx.ResetAsync(); // the delivery retried the same run_scheduled
        await StartRunAsync(runId: 7);

        // no duplicate VM — every create attempt collided on the same Workflow-GUID name
        var plan = Assert.Single(_vm.CreatedPlans.Select(p => p.Name).Distinct());
        Assert.Equal(VmNameFor(workflow), plan);
        Assert.Equal("Running", _vm.StateOf(plan));
        // devices re-attached on the recovered attempt (drift repair, not destruction)
        Assert.Equal([
            ("pi-vm-" + workflow.ToString("N"), "docker-daemon"),
            ("pi-vm-" + workflow.ToString("N"), "eth0"),
            ("pi-vm-" + workflow.ToString("N"), "runs"),
            ("pi-vm-" + workflow.ToString("N"), "secrets")],
            _vm.AttachCalls.Select(c => (c.Vm, c.DeviceName)).Distinct());
        Assert.NotNull(await _store.GetVmAsync(workflow)); // the registry caught up
    }

    [Fact]
    public async Task The_startup_reap_destroys_vms_the_registry_does_not_know()
    {
        // one workflow's VM registered, one orphan (crashed provisioning), one foreign VM
        await _fx.SeedCorrelationAsync(2, 7); // the registered workflow's parent row
        var workflow = TestWorkflowIds.Two;
        await _vm.CreateAsync(new VmPlan(VmNameFor(workflow), "fpr", []), CancellationToken.None);
        await _store.UpsertVmAsync(new VmEntry(workflow, VmNameFor(workflow), 23000));
        var orphan = $"pi-vm-{Guid.Parse("f0000000-0000-0000-0000-000000000001"):N}";
        await _vm.CreateAsync(new VmPlan(orphan, "fpr", []), CancellationToken.None);
        const string foreign = "someone-elses-vm";
        await _vm.CreateAsync(new VmPlan(foreign, "fpr", []), CancellationToken.None);

        await _manager.ReapOrphansAsync(CancellationToken.None);

        Assert.Contains(orphan, _vm.DeleteCalls);        // the orphan was reaped
        Assert.DoesNotContain(VmNameFor(workflow), _vm.DeleteCalls); // the registered VM stayed
        Assert.DoesNotContain(foreign, _vm.DeleteCalls);             // foreign instances untouched
    }

    // ---- the idle VM sweep (ticket #111): the periodic safety net behind the settle-stops

    /// <summary>Registers the workflow's VM in the fake daemon and the registry, RUNNING.
    /// This is the sweep's canonical candidate.</summary>
    private async Task RegisterRunningVmAsync(Guid workflowId, int port = 23005)
    {
        await _store.UpsertVmAsync(new VmEntry(workflowId, VmNameFor(workflowId), port));
        await _vm.CreateAsync(new VmPlan(VmNameFor(workflowId), "fpr", []), CancellationToken.None);
        await _vm.StartAndWaitRunningAsync(VmNameFor(workflowId), TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    /// <summary>Back-dates the workflow's last settle (the sweep's idle anchor) so the VM
    /// looks well idle past the default 10-minute threshold.</summary>
    private Task AgeLastSettleAsync(Guid workflowId) =>
        BackdateAsync($"UPDATE run_container SET finished_at = finished_at - interval '30 minutes' WHERE workflow_id = '{workflowId}'");

    /// <summary>Back-dates the VM row's creation — the no-runs-yet fallback anchor.</summary>
    private Task AgeVmRowAsync(Guid workflowId) =>
        BackdateAsync($"UPDATE orch_vm SET created_at = created_at - interval '30 minutes' WHERE workflow_id = '{workflowId}'");

    private async Task BackdateAsync(string sql)
    {
        await using var cmd = _fx.DataSource.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>A settled run for the workflow (the anchor a sweep reads from the registry).</summary>
    private async Task SeedSettledRunAsync(long runId, Guid workflowId)
    {
        await RunContainerSchema.SeedRunAsync(_fx, runId,
            input: System.Text.Json.JsonSerializer.Serialize(StubInput(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        await _store.InsertAsync(new RunEntry(runId, workflowId, StubInput(), "container-" + runId, "token", DateTime.UtcNow), "cid", CancellationToken.None);
        await _store.MarkFinishedAsync(runId, CancellationToken.None);
    }

    [Fact]
    public async Task The_idle_sweep_stops_a_running_registry_known_vm_past_the_threshold()
    {
        // the leak the sweep exists for (ticket #111): a settle that never reached the VM
        // (deploy drift, a lost settle) — RUNNING, registry-known, minutes idle
        var workflow = TestWorkflowIds.Two;
        await SeedSettledRunAsync(runId: 7, workflow);
        await RegisterRunningVmAsync(workflow);
        await AgeLastSettleAsync(workflow);

        await _manager.SweepIdleVmsAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        Assert.Equal([VmNameFor(workflow)], _vm.StopCalls); // stopped, the #98 idle posture
        Assert.Empty(_vm.DeleteCalls);                      // never destroyed, the row survives
        Assert.NotNull(await _store.GetVmAsync(workflow));
    }

    [Fact]
    public async Task The_idle_sweep_anchors_on_the_vm_row_for_a_workflow_with_no_runs()
    {
        // provisioning crashed before the first Run claimed: no run rows at all — the
        // registry row's creation anchors the idle window instead
        var workflow = TestWorkflowIds.Two;
        await _fx.SeedCorrelationAsync(2, 107); // orch_vm is FK-restricted to orch_workflow
        await RegisterRunningVmAsync(workflow);
        await AgeVmRowAsync(workflow);

        await _manager.SweepIdleVmsAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        Assert.Equal([VmNameFor(workflow)], _vm.StopCalls);
    }

    [Fact]
    public async Task The_idle_sweep_spares_a_vm_with_an_in_flight_run()
    {
        var workflow = TestWorkflowIds.Two;
        await SeedSettledRunAsync(runId: 7, workflow);
        await RegisterRunningVmAsync(workflow);
        await AgeLastSettleAsync(workflow);
        // a fresh claim: the run row exists, finished_at is null — the VM is owned
        await RunContainerSchema.SeedRunAsync(_fx, runId: 8);
        await _store.InsertAsync(new RunEntry(8, workflow, StubInput(), "container-8", "token", DateTime.UtcNow), "cid8", CancellationToken.None);

        await _manager.SweepIdleVmsAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        Assert.Empty(_vm.StopCalls);
    }

    [Fact]
    public async Task The_idle_sweep_spares_a_freshly_settled_workflow()
    {
        // the settle-stop (ticket #98) just ran: the anchor is seconds old — the sweep's
        // minutes-scale threshold must never double-stop (or race a fresh claim)
        var workflow = TestWorkflowIds.Two;
        await SeedSettledRunAsync(runId: 7, workflow);
        await RegisterRunningVmAsync(workflow);

        await _manager.SweepIdleVmsAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        Assert.Empty(_vm.StopCalls);
    }

    [Fact]
    public async Task The_idle_sweep_spares_stopped_transitional_and_gone_vms()
    {
        // orch_vm is FK-restricted to orch_workflow: the extra workflows' rows must exist
        await _fx.SeedCorrelationAsync(2, 106);
        await _fx.SeedCorrelationAsync(3, 103);
        await _fx.SeedCorrelationAsync(4, 104);
        await _fx.SeedCorrelationAsync(5, 105);
        var workflow = TestWorkflowIds.Two;
        await _store.UpsertVmAsync(new VmEntry(workflow, VmNameFor(workflow), 23005));
        await _vm.CreateAsync(new VmPlan(VmNameFor(workflow), "fpr", []), CancellationToken.None); // Stopped — the normal posture
        _vm.PlantVm("pi-vm-starting", "Starting");         // transitional (#106's ActiveVmStates)
        _vm.PlantVm("pi-vm-restoring", "Restoring");
        await _store.UpsertVmAsync(new VmEntry(TestWorkflowIds.For(3), "pi-vm-starting", 23006));
        await _store.UpsertVmAsync(new VmEntry(TestWorkflowIds.For(4), "pi-vm-restoring", 23007));
        var goneWorkflow = TestWorkflowIds.For(5);
        await _store.UpsertVmAsync(new VmEntry(goneWorkflow, "pi-vm-gone", 23008)); // registry row, daemon knows nothing

        await _manager.SweepIdleVmsAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        Assert.Empty(_vm.StopCalls);
    }

    [Fact]
    public async Task One_failing_vm_does_not_blind_the_idle_sweep()
    {
        // the RunWatchdog.SweepAsync pattern: one workflow's Incus outage must not stop the
        // sweep from handling the other workflows' VMs on the same tick
        var broken = TestWorkflowIds.Two;
        var healthy = TestWorkflowIds.For(3);
        await _fx.SeedCorrelationAsync(3, 8); // orch_vm is FK-restricted to orch_workflow
        await SeedSettledRunAsync(runId: 7, broken);
        await RegisterRunningVmAsync(broken);
        await AgeLastSettleAsync(broken);
        await SeedSettledRunAsync(runId: 8, healthy);
        await RegisterRunningVmAsync(healthy);
        await AgeLastSettleAsync(healthy);
        _vm.StateReadThrows.Add(VmNameFor(broken));

        await _manager.SweepIdleVmsAsync(TimeSpan.FromMinutes(5), CancellationToken.None);

        Assert.Equal([VmNameFor(healthy)], _vm.StopCalls); // the healthy one was still handled
    }

    [Fact]
    public async Task Direct_mode_touches_no_vm()
    {
        var consumer = new RunWorkerConsumer(
            new StaticProvisionerSource(_docker), _log, _log, _store, NullWorkflowVmManager.Instance,
            new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.Group()),
            new FixedOptionsMonitor<BridgeOptions>(TestBridgeSettings.Group()),
            Options.Create(TestRunWorkerSettings.Env(o => o.WorkspaceRoot = _workspace)),
            Options.Create(TestIncus.Options()),
            NullLogger<RunWorkerConsumer>.Instance);
        var input = StubInput();
        await RunContainerSchema.SeedRunAsync(_fx, runId: 7,
            input: System.Text.Json.JsonSerializer.Serialize(input, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

        await consumer.HandleAsync(new RunScheduled { RunId = 7, WorkflowId = TestWorkflowIds.Two, Input = input },
            attempt: 1, causationId: 0, CancellationToken.None);
        await consumer.HandleAsync(new AgentCallback { RunId = 7, Route = "completed", Body = null },
            attempt: 1, causationId: 0, CancellationToken.None);
        await consumer.HandleAsync(new WorkflowVmReleaseRequested
            { Owner = "o", Repo = "r", ItemNumber = 1, WorkflowId = TestWorkflowIds.Two, Reason = "closed" },
            attempt: 1, causationId: 0, CancellationToken.None);

        Assert.Empty(_vm.CreatedPlans);  // the direct posture provisions no VM,
        Assert.Empty(_vm.DeleteCalls);   // destroys none, and the container flow ran as before
        Assert.NotNull(_docker.LastPlan);
        Assert.Single((await _fx.AppendedAsync()).OfType<RunCompleted>());
    }
}

/// <summary>
/// The manager's own convergence rules (ADR-0010): the daemon port is stable per workflow
/// (registry-backed allocation), a crashed provisioning converges on retry without a
/// duplicate VM or a wedge, destroy and stop are registry-guarded, and the device plan
/// carries the host roots at their existing absolute paths.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowVmManagerTests : IAsyncLifetime
{
    private readonly PostgresFixture _fx;
    private readonly RunRegistryStore _store;
    private readonly FakeVmProvisioner _vm = new();
    private readonly FakeVmDaemonProbe _probe = new();
    private readonly WorkflowVmManager _manager;

    public async Task InitializeAsync()
    {
        // orch_vm is FK-restricted to orch_workflow: the tests' workflow rows must exist
        await _fx.ResetAsync();
        await _fx.SeedCorrelationAsync(2, 7);
        await _fx.SeedCorrelationAsync(3, 8);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public WorkflowVmManagerTests(PostgresFixture fx)
    {
        _fx = fx;
        _store = RunContainerSchema.Store(fx);
        _manager = new WorkflowVmManager(
            _vm, _probe, _store,
            Options.Create(TestIncus.Options()),
            Options.Create(TestRunWorkerSettings.Env(o => o.WorkspaceRoot = "/host/runs")),
            new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.Group()),
            NullLogger<WorkflowVmManager>.Instance);
    }

    private WorkflowVmManager Manager(IncusOptions? incus = null, RunWorkerOptions? run = null,
        RunWorkerOptions? env = null) =>
        new(_vm, _probe, _store, Options.Create(incus ?? TestIncus.Options()),
            Options.Create(env ?? TestRunWorkerSettings.CommittedGroup()),
            new FixedOptionsMonitor<RunWorkerOptions>(run ?? TestRunWorkerSettings.CommittedGroup()),
            NullLogger<WorkflowVmManager>.Instance);

    [Fact]
    public async Task The_vm_resource_limits_honor_explicit_knob_overrides()
    {
        // ticket #100: the limits are configuration (Incus:VmCpu / Incus:VmMemory), not
        // constants — each dev machine pins its own resource shape
        var incus = TestIncus.Options();
        incus.VmCpu = 8;
        incus.VmMemory = "16GiB";
        var manager = Manager(incus: incus);

        await manager.EnsureRunningAsync(TestWorkflowIds.Two, CancellationToken.None);

        var plan = Assert.Single(_vm.CreatedPlans);
        Assert.Equal("8", plan.Config!["limits.cpu"]);
        Assert.Equal("16GiB", plan.Config!["limits.memory"]);
    }

    [Fact]
    public async Task The_registry_backed_port_is_reused_not_reallocated()
    {
        // a later Run of the same workflow (worker restarted in between): the registry row's
        // port is authoritative — stop/inspect/reconnect survive restarts on it
        await _store.UpsertVmAsync(new VmEntry(TestWorkflowIds.Two, "pi-vm-" + TestWorkflowIds.Two.ToString("N"), 23005));

        await _manager.EnsureRunningAsync(TestWorkflowIds.Two, CancellationToken.None);

        var proxy = Assert.IsType<VmProxyDevice>(_vm.DevicesOf("pi-vm-" + TestWorkflowIds.Two.ToString("N")).Single(d => d.Name == "docker-daemon"));
        Assert.Equal("tcp:10.154.34.1:23005", proxy.ListenAddress);
        Assert.Equal($"tcp:10.154.34.{10 + 23005 % 245}:2375", proxy.ConnectAddress);
    }

    [Fact]
    public async Task Port_allocation_skips_ports_other_workflows_registered()
    {
        await _store.UpsertVmAsync(new VmEntry(TestWorkflowIds.For(3), "pi-vm-other", 23000));

        await Manager(incus: TestIncus.Options()).EnsureRunningAsync(TestWorkflowIds.Two, CancellationToken.None);

        var registered = await _store.GetVmAsync(TestWorkflowIds.Two);
        Assert.Equal(23001, registered!.Port); // the claimed 23000 was skipped
    }

    [Fact]
    public async Task A_bridge_without_an_ipv4_address_fails_the_provisioning_closed()
    {
        // the bridge IP is configuration (Incus:BridgeIp, compose's INCUS_BRIDGE_IP): a
        // restricted certificate sees a redacted network config, so the manager has no
        // daemon-side fallback — empty configuration is the misconfigured case
        var incus = TestIncus.Options();
        incus.BridgeIp = "";
        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => Manager(incus: incus)
                .EnsureRunningAsync(TestWorkflowIds.Two, CancellationToken.None));
        Assert.Null(await _store.GetVmAsync(TestWorkflowIds.Two));
    }

    [Fact]
    public async Task A_start_failure_throws_and_records_nothing_the_retry_converges()
    {
        _vm.StartSucceeds = false;

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => _manager.EnsureRunningAsync(TestWorkflowIds.Two, CancellationToken.None));
        Assert.Null(await _store.GetVmAsync(TestWorkflowIds.Two)); // the registry is the authority — nothing recorded

        _vm.StartSucceeds = true;
        await _manager.EnsureRunningAsync(TestWorkflowIds.Two, CancellationToken.None);
        Assert.Equal("Running", _vm.StateOf("pi-vm-" + TestWorkflowIds.Two.ToString("N")));
        Assert.NotNull(await _store.GetVmAsync(TestWorkflowIds.Two));
    }

    [Fact]
    public async Task Destroy_stops_a_running_vm_before_delete()
    {
        // observed live (ticket #100's acceptance run): a workflow whose Run never settled
        // leaves its VM Running — the daemon refuses `incus delete` with 400 "Instance is
        // running", so the destroy stops first (idempotent: a settled VM is already stopped)
        await _store.UpsertVmAsync(new VmEntry(TestWorkflowIds.Two, "pi-vm-" + TestWorkflowIds.Two.ToString("N"), 23005));
        await _vm.CreateAsync(new VmPlan("pi-vm-" + TestWorkflowIds.Two.ToString("N"), "fpr", []), CancellationToken.None);
        await _vm.StartAndWaitRunningAsync("pi-vm-" + TestWorkflowIds.Two.ToString("N"), TimeSpan.FromSeconds(5), CancellationToken.None);

        await _manager.DestroyAsync(TestWorkflowIds.Two, CancellationToken.None);

        Assert.Equal(["pi-vm-" + TestWorkflowIds.Two.ToString("N")], _vm.StopCalls);
        Assert.Equal(["pi-vm-" + TestWorkflowIds.Two.ToString("N")], _vm.DeleteCalls);
        Assert.Null(await _store.GetVmAsync(TestWorkflowIds.Two));
    }

    [Fact]
    public async Task Destroy_without_a_registry_row_is_a_no_op()
    {
        await _vm.CreateAsync(new VmPlan("pi-vm-something", "fpr", []), CancellationToken.None);

        await _manager.DestroyAsync(TestWorkflowIds.Two, CancellationToken.None);

        Assert.Empty(_vm.DeleteCalls); // the manager never destroys what the registry doesn't own
        Assert.Equal("Stopped", _vm.StateOf("pi-vm-something"));
    }

    [Fact]
    public async Task Stop_without_a_registry_row_is_a_no_op()
    {
        await _vm.CreateAsync(new VmPlan("pi-vm-something", "fpr", []), CancellationToken.None);

        await _manager.StopAsync(TestWorkflowIds.Two, CancellationToken.None);

        Assert.Empty(_vm.StopCalls);
    }

    [Fact]
    public async Task The_active_vm_count_reads_live_states_of_system_prefixed_instances_only()
    {
        // the capacity limit's count source (ADR-0010 amendment #106): a Running VM, a VM
        // still starting (holds a slot), a Stopped one (holds none), an Error one (holds
        // none), plus a non-system VM and an orphan — the daemon-side truth includes what
        // the registry does not know
        await _vm.CreateAsync(new VmPlan("pi-vm-" + TestWorkflowIds.Two.ToString("N"), "fpr", []), CancellationToken.None);
        _vm.SetVmState("pi-vm-" + TestWorkflowIds.Two.ToString("N"), "Running");
        await _vm.CreateAsync(new VmPlan("pi-vm-" + TestWorkflowIds.For(3).ToString("N"), "fpr", []), CancellationToken.None);
        _vm.SetVmState("pi-vm-" + TestWorkflowIds.For(3).ToString("N"), "Starting");
        await _vm.CreateAsync(new VmPlan("pi-vm-" + TestWorkflowIds.For(4).ToString("N"), "fpr", []), CancellationToken.None);
        _vm.SetVmState("pi-vm-" + TestWorkflowIds.For(4).ToString("N"), "Stopped");
        _vm.PlantVm("pi-vm-orphaned-crash", "Running");
        _vm.PlantVm("some-other-project-vm", "Running");
        _vm.PlantVm("pi-vm-broken", "Error");

        var active = await _manager.ActiveVmsAsync(CancellationToken.None);

        Assert.Equal(3, active); // running + starting + orphan; stopped, error and foreign hold no slot
    }

    [Fact]
    public async Task Direct_mode_counts_zero_active_vms()
    {
        _vm.PlantVm("pi-vm-" + TestWorkflowIds.Two.ToString("N"), "Running");

        Assert.Equal(0, await NullWorkflowVmManager.Instance.ActiveVmsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task The_device_plan_omits_secrets_when_none_are_configured()
    {
        var manager = Manager(
            incus: new IncusOptions { Endpoint = "https://127.0.0.1:8443", CertificateFile = "/etc/pi-agent/secrets/incus-client.pem", Project = "azh", BridgeIp = "10.154.34.1", BaseImageFingerprint = "fpr", RegistryPort = 5000, VmCpu = 6, VmMemory = "6GiB", MaxActiveVms = 3, DaemonPortBase = 23000, DaemonPortRange = 200, VmStartTimeoutSeconds = 120, DaemonRestartTimeoutSeconds = 30, VmAgentBootTimeoutSeconds = 60, WorkspaceRoot = "/var/lib/pi-agent/workspaces" },
            run: TestRunWorkerSettings.Group(),
            env: new RunWorkerOptions { WorkspaceRoot = "/host/runs", SecretsDir = "" });

        await manager.EnsureRunningAsync(TestWorkflowIds.Two, CancellationToken.None);

        var devices = _vm.DevicesOf("pi-vm-" + TestWorkflowIds.Two.ToString("N"));
        Assert.Equal(["docker-daemon", "eth0", "runs"], devices.Select(d => d.Name).Order().ToList());
    }

    [Fact]
    public async Task The_device_plan_uses_the_workspace_host_root_override()
    {
        // the worker's own container view differs from the host path (ADR-0010): the disk
        // device must carry the HOST path the VM's daemon resolves the binds from
        var manager = Manager(
            incus: new IncusOptions { Endpoint = "https://127.0.0.1:8443", CertificateFile = "/etc/pi-agent/secrets/incus-client.pem", Project = "azh", BridgeIp = "10.154.34.1", BaseImageFingerprint = "fpr", RegistryPort = 5000, VmCpu = 6, VmMemory = "6GiB", MaxActiveVms = 3, DaemonPortBase = 23000, DaemonPortRange = 200, VmStartTimeoutSeconds = 120, DaemonRestartTimeoutSeconds = 30, VmAgentBootTimeoutSeconds = 60, WorkspaceRoot = "/var/lib/pi-agent/workspaces" },
            run: TestRunWorkerSettings.Group(),
            env: new RunWorkerOptions { WorkspaceRoot = "/var/lib/pi-agent/runs", WorkspaceHostRoot = "/host/runs" });

        await manager.EnsureRunningAsync(TestWorkflowIds.Two, CancellationToken.None);

        var runs = Assert.IsType<VmDiskDevice>(_vm.DevicesOf("pi-vm-" + TestWorkflowIds.Two.ToString("N")).Single(d => d.Name == "runs"));
        Assert.Equal("/host/runs", runs.HostPath);
        Assert.Equal("/host/runs", runs.VmPath);
    }
}

/// <summary>
/// The allocation edge the incus smoke surfaced: a crashed provisioning leaves a VM whose
/// pinned VM address derives from its daemon port — a port the registry does not claim.
/// Allocating that port for another workflow would double-book the IP (the VM's start
/// fails with "IP address already defined on another NIC"), so existing VMs outside the
/// registry claim their ports too.
/// </summary>
[Collection("PostgresLog")]
public sealed class WorkflowVmAllocationTests : IAsyncLifetime
{
    private readonly PostgresFixture _fx;
    private readonly RunRegistryStore _store;
    private readonly FakeVmProvisioner _vm = new();
    private readonly FakeVmDaemonProbe _probe = new();

    public async Task InitializeAsync()
    {
        await _fx.ResetAsync();
        await _fx.SeedCorrelationAsync(2, 7); // the provisioned workflow's parent row
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public WorkflowVmAllocationTests(PostgresFixture fx)
    {
        _fx = fx;
        _store = RunContainerSchema.Store(fx);
    }

    private WorkflowVmManager Manager() =>
        new(_vm, _probe, _store,
            Options.Create(new IncusOptions { Endpoint = "https://127.0.0.1:8443", CertificateFile = "/etc/pi-agent/secrets/incus-client.pem", Project = "azh", BridgeIp = "10.154.34.1", BaseImageFingerprint = "fpr", RegistryPort = 5000, VmCpu = 6, VmMemory = "6GiB", MaxActiveVms = 3, DaemonPortBase = 23790, DaemonPortRange = 20, VmStartTimeoutSeconds = 120, DaemonRestartTimeoutSeconds = 30, VmAgentBootTimeoutSeconds = 60, WorkspaceRoot = "/var/lib/pi-agent/workspaces" }),
            Options.Create(new RunWorkerOptions { WorkspaceRoot = "/host/runs", WorkspaceHostRoot = "/host/runs" }),
            new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.Group()),
            NullLogger<WorkflowVmManager>.Instance);

    [Fact]
    public async Task An_orphan_vm_claims_its_port_so_its_derived_ip_is_not_double_booked()
    {
        // the crashed attempt: the VM exists with its proxy device, the registry does not
        // know it (port 23796 → VM address .41; a registry-blind allocation would hand out
        // the same port and the same IP to the next workflow)
        await _vm.CreateAsync(new VmPlan("pi-vm-orphan", "fpr",
            [new VmProxyDevice("docker-daemon", "tcp:10.154.34.1:23796", "tcp:10.154.34.41:2375")]),
            CancellationToken.None);

        await Manager().EnsureRunningAsync(TestWorkflowIds.Two, CancellationToken.None);

        var registered = await _store.GetVmAsync(TestWorkflowIds.Two);
        Assert.NotEqual(23796, registered!.Port); // the orphan's port was skipped
    }
}
