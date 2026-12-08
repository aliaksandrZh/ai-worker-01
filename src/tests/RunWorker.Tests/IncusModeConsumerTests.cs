using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Events.Postgres;
using PiAgent.RunWorker;
using PiAgent.RunWorker.Docker;
using PiAgent.RunWorker.Incus;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The tracer's posture switch on the consumer seam (ticket #85, ADR-0010): in incus mode
/// the agent container is provisioned by the workflow VM's daemon (the endpoint resolved
/// from the registry), the agent receives DOCKER_HOST for its VM's daemon and a callback
/// base pointing at the bridge gateway, and the agent network is ensured on the VM daemon.
/// A direct-mode Run behaves exactly as before — the explicit regression check.
/// </summary>
[Collection("PostgresLog")]
public sealed class IncusModeConsumerTests : IAsyncLifetime
{
    private readonly PostgresFixture _fx;
    private readonly EventQueueStore _log;
    private readonly RunRegistryStore _store;
    private readonly FakeVmProvisioner _vm = new();
    private readonly FakeVmDaemonProbe _probe = new();
    private readonly RecordingProvisioner _docker = new();
    private readonly string _workspace;
    private readonly WorkflowVmManager _manager;
    private static readonly Guid Workflow = TestWorkflowIds.Two;

    public IncusModeConsumerTests(PostgresFixture fx)
    {
        _fx = fx;
        _log = fx.Log;
        _store = RunContainerSchema.Store(fx);
        _workspace = Path.Combine(Path.GetTempPath(), "pi-incus-consumer-tests", Guid.NewGuid().ToString("N"));
        _manager = new WorkflowVmManager(
            _vm, _probe, _store,
            Options.Create(TestIncus.Options()),
            Options.Create(TestRunWorkerSettings.Env(o => { o.SecretsHostDir = "/host/secrets"; o.WorkspaceRoot = _workspace; })),
            new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.Group()),
            NullLogger<WorkflowVmManager>.Instance);
    }

    public Task InitializeAsync() => _fx.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private RunWorkerConsumer IncusConsumer(IncusOptions? incus = null, int maxActiveVms = 3) =>
        new(new StaticProvisionerSource(_docker), _log, _log, _store, _manager,
            new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.Group()),
            new FixedOptionsMonitor<BridgeOptions>(TestBridgeSettings.Group()),
            Options.Create(TestRunWorkerSettings.Env(o =>
            {
                o.WorkspaceRoot = _workspace;
                o.ProvisionMode = ProvisionMode.Incus;
            })),
            Options.Create(incus ?? new IncusOptions { MaxActiveVms = maxActiveVms }),
            NullLogger<RunWorkerConsumer>.Instance);

    private RunWorkerConsumer DirectConsumer() =>
        new(new StaticProvisionerSource(_docker), _log, _log, _store, NullWorkflowVmManager.Instance,
            new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.Group()),
            new FixedOptionsMonitor<BridgeOptions>(TestBridgeSettings.Group()),
            Options.Create(TestRunWorkerSettings.Env(o => o.WorkspaceRoot = _workspace)),
            Options.Create(new IncusOptions()),
            NullLogger<RunWorkerConsumer>.Instance);

    private static RunInput StubInput() => new RunInput
    {
        Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = null,
        Command = "/start", Profile = "stub",
        AgentBranch = null, DefaultBranch = "main", ReviewHeadSha = null,
    };

    private async Task StartRunAsync(RunWorkerConsumer consumer, long runId = 7)
    {
        var input = StubInput();
        await RunContainerSchema.SeedRunAsync(_fx, runId,
            input: System.Text.Json.JsonSerializer.Serialize(input,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));
        await consumer.HandleAsync(new RunScheduled { RunId = runId, WorkflowId = Workflow, Input = input },
            attempt: 1, causationId: 0, CancellationToken.None);
    }

    private void PlantActiveVms(int count)
    {
        for (var i = 1; i <= count; i++)
        {
            var name = $"pi-vm-{TestWorkflowIds.For(i + 10):N}";
            _vm.PlantVm(name, "Running");
        }
    }

    [Fact]
    public async Task A_run_claimed_beyond_the_active_vm_ceiling_is_deferred_without_side_effects()
    {
        // the capacity limit (ADR-0010 amendment #106): at the ceiling the claim throws
        // DeferredDeliveryException BEFORE any side effect — no VM provisioned or started,
        // no run tree, no container, no run_processing and no run_failed — the runner will
        // re-claim the event after the poll interval
        PlantActiveVms(3);

        await Assert.ThrowsAsync<DeferredDeliveryException>(() => StartRunAsync(IncusConsumer(maxActiveVms: 3)));

        Assert.Empty(_vm.CreatedPlans);
        Assert.Empty(_vm.StartCalls);
        Assert.Empty(_docker.NetworkEnsures);
        Assert.Null(_docker.LastPlan);
        Assert.DoesNotContain(await _fx.AppendedAsync(), e => e is RunProcessing or RunFailed);
    }

    [Fact]
    public async Task The_capacity_limit_comes_from_the_settings_file()
    {
        // ticket #120: the ceiling is a settings-file value (ADR-0011) — a claim beyond the
        // file's MaxActiveVms defers exactly as the explicit-knob shape does, no code default
        PlantActiveVms(2);
        var incus = IncusSettingsTests.Resolve("""
            {
              "VmCpu": 6,
              "VmMemory": "6GiB",
              "MaxActiveVms": 2,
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

        await Assert.ThrowsAsync<DeferredDeliveryException>(() => StartRunAsync(IncusConsumer(incus)));

        Assert.Empty(_vm.CreatedPlans);
        Assert.DoesNotContain(await _fx.AppendedAsync(), e => e is RunProcessing or RunFailed);
    }

    [Fact]
    public async Task The_deferred_run_starts_once_a_slot_frees()
    {
        PlantActiveVms(3);
        var consumer = IncusConsumer(maxActiveVms: 3);
        await Assert.ThrowsAsync<DeferredDeliveryException>(() => StartRunAsync(consumer));

        // a Run settles somewhere else → its VM stops → the same event's next claim admits
        _vm.SetVmState($"pi-vm-{TestWorkflowIds.For(11):N}", "Stopped");
        await StartRunAsync(consumer, runId: 8);

        Assert.Contains((await _fx.AppendedAsync()).OfType<RunProcessing>(), _ => _.RunId == 8);
    }

    [Fact]
    public async Task Direct_mode_and_zero_limit_are_never_limited()
    {
        // direct mode provisions no VMs — the limit is an incus-mode fact (the amendment)
        await StartRunAsync(DirectConsumer());
        Assert.NotNull(_docker.LastPlan);

        // 0 = unlimited: even a saturated daemon admits the claim
        PlantActiveVms(5);
        await StartRunAsync(IncusConsumer(maxActiveVms: 0), runId: 8);
        Assert.Contains((await _fx.AppendedAsync()).OfType<RunProcessing>(), _ => _.RunId == 8);
    }

    [Fact]
    public async Task Incus_mode_exports_the_vm_daemon_and_the_bridge_callback_base()
    {
        var consumer = IncusConsumer();
        await StartRunAsync(consumer);

        var plan = _docker.LastPlan!;
        var port = (await _store.GetVmAsync(Workflow))!.Port;
        // the agent container's daemon handle: the VM's pinned address (derived from the port)
        Assert.Contains($"DOCKER_HOST=tcp://10.154.34.{10 + port % 245}:2375", plan.Env);
        // the callbacks flow through the bridge publication: the app host's HTTP surface
        // published on the bridge interface (the VM's view of the host is the gateway)
        Assert.Contains("PI_CALLBACK_BASE_URL=http://10.154.34.1:8080", plan.Env);
        // the container plan: same image reference, same name, same binds except the
        // workspace — it binds the VM-internal ext4 directory (ticket #86), not the host
        // run-tree share (virtiofs breaks MSBuild's mmap)
        Assert.Equal("agent-stub:latest", plan.Image);
        Assert.Equal("pi-session-7", plan.Name);
        Assert.Contains("/var/lib/pi-agent/workspaces/run-7:/workspace", plan.Binds);
        Assert.DoesNotContain(plan.Binds, b => b.EndsWith("workspace:/workspace") && b.StartsWith(_workspace));
        // the other run-tree binds stay on the host share (the Worker's provisioning plane)
        Assert.Contains($"{_workspace}/run-7/logs:/logs", plan.Binds);
        Assert.Contains($"{_workspace}/run-7/spool:/spool", plan.Binds);
        Assert.Contains($"{_workspace}/run-7/input.json:/run/input.json:ro", plan.Binds);
        // the VM workspace directory was created owned by the container user from birth
        Assert.Contains(_vm.MkdirCalls, c => c.Path == "/var/lib/pi-agent/workspaces"
            && c.Uid == 1000 && c.Gid == 1000 && c.Mode == "0755");
        Assert.Contains(_vm.MkdirCalls, c => c.Path == "/var/lib/pi-agent/workspaces/run-7"
            && c.Uid == 1000 && c.Gid == 1000 && c.Mode == "0755");
        // the run reached run_processing: the VM came up and the container started
        Assert.Contains((await _fx.AppendedAsync()).OfType<RunProcessing>(), _ => _.RunId == 7);
    }

    [Fact]
    public async Task The_consumer_provisioned_vm_carries_the_resource_limits()
    {
        // ticket #100: the VM the consumer's EnsureRunningAsync provisions pins the resource
        // shape from the Incus:VmCpu / Incus:VmMemory knobs — an unbounded VM froze under a
        // heavy build inside it; the limits travel in the VM plan the manager creates
        var consumer = IncusConsumer();
        await StartRunAsync(consumer);

        var vmPlan = Assert.Single(_vm.CreatedPlans);
        Assert.Equal("6", vmPlan.Config!["limits.cpu"]);
        Assert.Equal("6GiB", vmPlan.Config!["limits.memory"]);
    }

    [Fact]
    public async Task Incus_mode_ensures_the_agent_network_and_skips_the_image_precheck()
    {
        var consumer = IncusConsumer();
        await StartRunAsync(consumer);

        // the VM daemon starts with no networks — the agent network is ensured there
        Assert.Equal(new[] { "pi-agent-net" }, _docker.NetworkEnsures);
        // the profile image arrives through the VM daemon's registry mirror: the pull happens
        // transparently at container create, so there is no image-existence precheck
        Assert.Equal(0, _docker.ImageChecks);
    }

    [Fact]
    public async Task A_direct_mode_run_behaves_exactly_as_before()
    {
        // the explicit regression check (ticket #85): the host daemon, the image precheck,
        // the compose callback base, no VM, no DOCKER_HOST, no network ensure
        var consumer = DirectConsumer();
        await StartRunAsync(consumer);

        var plan = _docker.LastPlan!;
        Assert.Contains("PI_CALLBACK_BASE_URL=http://app-host:8080", plan.Env);
        Assert.DoesNotContain(plan.Env, e => e.StartsWith("DOCKER_HOST="));
        Assert.Equal(1, _docker.ImageChecks); // the fail-closed image precheck ran
        Assert.Empty(_docker.NetworkEnsures);
        Assert.Empty(_vm.CreatedPlans);
        Assert.Empty(_vm.ExecCalls);
        Assert.Contains((await _fx.AppendedAsync()).OfType<RunProcessing>(), _ => _.RunId == 7);
    }

    [Fact]
    public async Task Incus_mode_settles_through_the_vm_daemon_and_stops_the_vm()
    {
        var consumer = IncusConsumer();
        await StartRunAsync(consumer);

        await consumer.HandleAsync(new AgentCallback { RunId = 7, Route = "completed", Body = null },
            attempt: 1, causationId: 0, CancellationToken.None);

        // the terminal event settles the run and the VM returns to its idle posture
        Assert.Contains((await _fx.AppendedAsync()).OfType<RunCompleted>(), _ => _.RunId == 7);
        Assert.Equal(1, _docker.StopCalls);
        Assert.Equal("Stopped", _vm.StateOf($"pi-vm-{Workflow:N}"));
    }

    [Fact]
    public async Task Incus_mode_provisioning_failure_fails_the_run()
    {
        // the substrate is a real failure path: an unreachable VM daemon (the registry's
        // port answered by a dead endpoint) fails provisioning, never wedges the worker
        var consumer = IncusConsumer();
        _docker.CreateException = new DockerProvisioningException("connection refused");
        await StartRunAsync(consumer);

        var failed = Assert.Single((await _fx.AppendedAsync()).OfType<RunFailed>());
        Assert.Contains("connection refused", failed.Cause);
        // the VM was ensured running before the container create failed — the Run's failure
        // parks it only after provisioning retries, so the VM goes idle here (ticket #98)
        Assert.Equal("Stopped", _vm.StateOf($"pi-vm-{Workflow:N}"));
        Assert.NotNull(await _store.GetVmAsync(Workflow)); // the registry row survives /resume
        Assert.Empty(_vm.DeleteCalls);
    }
}
