using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PiAgent.Events.Postgres;
using PiAgent.RunWorker;
using PiAgent.RunWorker.Incus;
using PiAgent.Tests.Postgres;
using Xunit;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The VM daemon's configuration ensure (ticket #85's image-delivery decision, owner-approved):
/// the provisioner pushes the registry mirror (daemon.json) and the tcp://0.0.0.0:2375 listener
/// drop-in into the VM, restarting its docker only on drift — and the endpoint facts an
/// incus-mode Run resolves from the registry + the managed bridge.
/// </summary>
[Collection("PostgresLog")]
public sealed class VmDaemonConfigTests : IAsyncLifetime
{
    private readonly PostgresFixture _fx;
    private readonly RunRegistryStore _store;
    private readonly FakeVmProvisioner _vm = new();
    private readonly FakeVmDaemonProbe _probe = new();
    private readonly WorkflowVmManager _manager;
    private readonly string _workspace;
    private static readonly Guid Workflow = TestWorkflowIds.Two;

    public VmDaemonConfigTests(PostgresFixture fx)
    {
        _fx = fx;
        _store = RunContainerSchema.Store(fx);
        _workspace = Path.Combine(Path.GetTempPath(), "pi-vm-daemon-tests", Guid.NewGuid().ToString("N"));
        var incusOptions = Options.Create(new IncusOptions
        {
            BaseImageFingerprint = "base-fingerprint",
            BridgeIp = "10.154.34.1",
            RegistryPort = 5000,
        });
        _manager = new WorkflowVmManager(
            _vm, _probe, _store, incusOptions,
            Options.Create(TestRunWorkerSettings.Env(o => { o.SecretsHostDir = "/host/secrets"; o.WorkspaceRoot = _workspace; })),
            new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.Group()),
            NullLogger<WorkflowVmManager>.Instance);
    }

    public Task InitializeAsync() => _fx.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private async Task EnsureRunningAsync()
    {
        await _fx.SeedCorrelationAsync(2, 7); // the workflow's parent row (the registry FK)
        await _manager.EnsureRunningAsync(Workflow, CancellationToken.None);
    }

    private int RegisteredPort() => _store.GetVmAsync(Workflow).Result!.Port;

    [Fact]
    public async Task The_first_ensure_pushes_mirror_and_listener_and_restarts_the_daemon()
    {
        await EnsureRunningAsync();

        var daemonJson = _vm.Files[WorkflowVmManager.DaemonJsonPath];
        Assert.Contains("\"registry-mirrors\": [\"http://10.154.34.1:5000\"]", daemonJson);
        Assert.Contains("\"insecure-registries\": [\"10.154.34.1:5000\"]", daemonJson);

        var dropIn = _vm.Files[WorkflowVmManager.DaemonDropInPath];
        Assert.Contains("-H tcp://0.0.0.0:2375", dropIn);
        Assert.Contains(_vm.MkdirCalls, c => c.Path == WorkflowVmManager.DaemonDropInDir);

        // the config restart and its systemd reload ran, in that order
        var execs = _vm.ExecCalls.Select(c => string.Join(' ', c.Command)).ToList();
        Assert.Contains("systemctl daemon-reload", execs);
        Assert.Contains("systemctl restart docker", execs);
        Assert.True(execs.IndexOf("systemctl daemon-reload") < execs.IndexOf("systemctl restart docker"));
    }

    [Fact]
    public async Task A_second_ensure_of_the_same_workflow_pushes_nothing()
    {
        await EnsureRunningAsync();
        var pushes = _vm.PushCalls.Count;
        var execs = _vm.ExecCalls.Count;
        Assert.True(pushes > 0); // sanity: the first ensure pushed

        await _manager.EnsureRunningAsync(Workflow, CancellationToken.None);

        Assert.Equal(pushes, _vm.PushCalls.Count);  // no drift, no re-push
        Assert.Equal(execs, _vm.ExecCalls.Count);   // and no second docker restart
    }

    [Fact]
    public async Task Drifted_config_is_repaired_on_the_next_ensure()
    {
        await EnsureRunningAsync();

        // the VM's config drifted (a manual change, a different image generation)
        _vm.Files[WorkflowVmManager.DaemonJsonPath] = "{}";
        var execs = _vm.ExecCalls.Count;

        await _manager.EnsureRunningAsync(Workflow, CancellationToken.None);

        // the drifted state was observed and repaired: the correct content is back and the
        // config restart ran again
        Assert.Equal(_manager.DaemonJson("10.154.34.1"), _vm.Files[WorkflowVmManager.DaemonJsonPath]);
        Assert.True(_vm.ExecCalls.Count > execs);
    }

    [Fact]
    public async Task The_endpoint_resolves_from_the_registry_and_the_bridge()
    {
        await EnsureRunningAsync();
        var port = RegisteredPort();

        var endpoint = await _manager.GetEndpointAsync(Workflow, CancellationToken.None);

        Assert.Equal("10.154.34.1", endpoint.BridgeIp);
        Assert.Equal(port, endpoint.Port);
        Assert.Equal($"tcp://10.154.34.{10 + port % 245}:2375", endpoint.DockerHost); // the agent's DOCKER_HOST
    }

    [Fact]
    public async Task The_restart_verification_polls_the_probe_through_the_proxy()
    {
        await EnsureRunningAsync();
        var port = RegisteredPort();

        // the effect verification after the docker restart: the probe answered the
        // NAT-proxy endpoint (the registry-keyed daemon URL), not the unix socket
        Assert.Contains($"10.154.34.1:{port}", _probe.Pings);
    }

    [Fact]
    public async Task A_daemon_that_never_comes_back_fails_the_ensure()
    {
        // the probe answers false forever → the bounded wait throws — provisioning fails
        // with a named cause, never wedges (the consumer turns it into RunFailed)
        _probe.Alive = false;
        var incusOptions = Options.Create(new IncusOptions
        {
            BaseImageFingerprint = "base-fingerprint",
            BridgeIp = "10.154.34.1",
            DaemonRestartTimeoutSeconds = 1,
        });
        var manager = new WorkflowVmManager(
            _vm, _probe, _store, incusOptions,
            Options.Create(TestRunWorkerSettings.Env(o => o.WorkspaceRoot = _workspace)),
            new FixedOptionsMonitor<RunWorkerOptions>(TestRunWorkerSettings.Group()),
            NullLogger<WorkflowVmManager>.Instance);
        await _fx.SeedCorrelationAsync(2, 7);

        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => manager.EnsureRunningAsync(Workflow, CancellationToken.None));
    }

    [Fact]
    public async Task An_endpoint_without_a_registered_vm_throws()
    {
        await Assert.ThrowsAsync<IncusProvisioningException>(
            () => _manager.GetEndpointAsync(Workflow, CancellationToken.None));
    }
}
