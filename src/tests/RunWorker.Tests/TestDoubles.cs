using Microsoft.Extensions.Options;
using PiAgent.RunWorker.Docker;
using PiAgent.RunWorker.Incus;

namespace PiAgent.RunWorker.Tests;

/// <summary>
/// The Runtime Bridge's Settings group as the committed deploy/config/settings.json carries
/// it (ticket #132) — the tests' explicit baseline; a test overrides the members it exercises.
/// </summary>
public static class TestBridgeSettings
{
    public static BridgeOptions CommittedGroup() => new()
    {
        HttpDeliveryTimeoutSeconds = 30,
        RetryBackoffSeconds = [1, 2, 4, 8, 16, 30],
        TerminalRetryIntervalSeconds = 30,
        EmptySpoolPollIntervalMs = 200,
        RpcCommandTimeoutMs = 60000,
        StopSettleWaitMs = 30000,
        StdinGraceMs = 10000,
        SigtermGraceMs = 5000,
        ChildProcessPollIntervalMs = 250,
        ChildProcessWaitIntervalMs = 3000,
        InputFile = "/run/input.json",
        Workspace = "/workspace",
        SessionDir = "/session",
        LogsDir = "/logs",
        SpoolDir = "/spool",
        MaxLogMb = 50,
        GitAuthorName = "pi-coder-agent",
        GitAuthorEmail = "pi-coder-agent@users.noreply.github.com",
        AgentManifest = "/opt/pi-agent/profile/agent.json",
        CcCompletionGuard = "",
        StubStayAlive = false,
    };

    /// <summary>The committed group with the test's overrides applied.</summary>
    public static BridgeOptions Group(params Action<BridgeOptions>[] overrides)
    {
        var options = CommittedGroup();
        foreach (var apply in overrides)
            apply(options);
        return options;
    }
}

/// <summary>
/// A complete Incus options DTO for the fake-provisioner tests: the values the committed
/// settings file carries (ticket #120 — the DTO has no code defaults, so tests state what
/// the fixture file would). Machine-plane values mirror compose.incus.yaml's wiring.
/// </summary>
public static class TestIncus
{
    public static IncusOptions Options() => new()
    {
        Endpoint = "https://127.0.0.1:8443",
        CertificateFile = "/etc/pi-agent/secrets/incus-client.pem",
        Project = "azh",
        BridgeIp = "10.154.34.1",
        ServerFingerprint = "",
        BaseImageFingerprint = "base-fingerprint",
        RegistryPort = 5000,
        VmCpu = 6,
        VmMemory = "6GiB",
        MaxActiveVms = 3,
        DaemonPortBase = 23000,
        DaemonPortRange = 200,
        VmStartTimeoutSeconds = 120,
        DaemonRestartTimeoutSeconds = 30,
        VmAgentBootTimeoutSeconds = 60,
        WorkspaceRoot = "/var/lib/pi-agent/workspaces",
        DaemonDropInName = "40-tcp-listener.conf",
        BridgeNetwork = "incusbr0",
        DockerDaemonPort = 2375,
        BaseImageAlias = "azh-run-base",
        BaseImageBuildVm = "azh-img-build",
        OperationWaitSeconds = 600,
        ConnectTimeoutSeconds = 5,
        ReadinessTimeoutSeconds = 3,
        AgentBootPollIntervalSeconds = 1,
        DaemonPollIntervalSeconds = 1,
    };
}

/// <summary>Records the provisioning calls the consumer makes; never talks to Docker.</summary>
public sealed class RecordingProvisioner : IContainerProvisioner
{
    public ContainerPlan? LastPlan { get; private set; }
    public int StopCalls { get; private set; }
    public bool ImageExists { get; set; } = true;
    public int ImageChecks { get; private set; }
    public string? LastCheckedImage { get; private set; }
    public List<string> NetworkEnsures { get; } = [];

    /// <summary>The snapshot the next GetContainerStateAsync returns (watchdog tests).</summary>
    public ContainerSnapshot NextSnapshot { get; set; } = new("running", null, null, null);

    /// <summary>An exception the next CreateContainerAsync throws (a substrate failure simulation).</summary>
    public Exception? CreateException { get; set; }

    public Task<string?> CreateContainerAsync(ContainerPlan plan, CancellationToken cancellationToken)
    {
        if (CreateException is { } exception)
        {
            CreateException = null;
            throw exception;
        }
        LastPlan = plan;
        return Task.FromResult<string?>("container-1");
    }

    public Task<bool> StartAndWaitRunningAsync(string container, TimeSpan timeout, TimeSpan pollInterval, CancellationToken cancellationToken) =>
        Task.FromResult(true);

    public Task<ContainerSnapshot> GetContainerStateAsync(string container, CancellationToken cancellationToken) =>
        Task.FromResult(NextSnapshot);

    public Task<bool> StopAsync(string container, CancellationToken cancellationToken)
    {
        StopCalls++;
        return Task.FromResult(true);
    }

    public Task<bool> RemoveAsync(string container, CancellationToken cancellationToken) => Task.FromResult(true);

    public Task<bool> ImageExistsAsync(string image, CancellationToken cancellationToken)
    {
        ImageChecks++;
        LastCheckedImage = image;
        return Task.FromResult(ImageExists);
    }

    public Task EnsureNetworkAsync(string network, CancellationToken cancellationToken)
    {
        NetworkEnsures.Add(network);
        return Task.CompletedTask;
    }
}

/// <summary>The VM daemon's liveness probe fake: answers `Alive` (default true — a healthy
/// restart), records the ping attempts; `false` drives the manager's wait into its timeout.</summary>
public sealed class FakeVmDaemonProbe : IVmDaemonProbe
{
    public bool Alive { get; set; } = true;
    public List<string> Pings { get; } = [];

    public Task<bool> PingAsync(string bridgeIp, int port, CancellationToken ct)
    {
        Pings.Add($"{bridgeIp}:{port}");
        return Task.FromResult(Alive);
    }
}

/// <summary>The substrate seam's fixed answer: one provisioner for every workflow — the
/// direct posture's shape (and every consumer test's shape).</summary>
public sealed class StaticProvisionerSource(IContainerProvisioner provisioner) : IContainerProvisionerSource
{
    public Task<IContainerProvisioner> ForWorkflowAsync(Guid workflowId, CancellationToken ct) =>
        Task.FromResult(provisioner);
}

/// <summary>Records the VM lifecycle calls the manager makes; a small state machine (gone →
/// created-with-devices → running/stopped → deleted) so convergence paths are drivable.</summary>
public sealed class FakeVmProvisioner : IVmProvisioner
{
    private sealed class FakeVm
    {
        public string State { get; set; } = "Stopped";
        public Dictionary<string, VmDevice> Devices { get; } = [];
    }

    public readonly List<VmPlan> CreatedPlans = [];
    public readonly List<string> StartCalls = [];
    public readonly List<string> StopCalls = [];
    public readonly List<string> DeleteCalls = [];
    public readonly List<(string Vm, string DeviceName)> AttachCalls = [];
    public readonly List<(string Vm, string Path, string Content)> PushCalls = [];
    public readonly List<(string Vm, string Path, int? Uid, int? Gid, string? Mode)> MkdirCalls = [];
    public readonly List<(string Vm, IReadOnlyList<string> Command)> ExecCalls = [];

    /// <summary>The files the VM's filesystem holds (path → content), seeded per test; a
    /// ReadFileAsync of an unknown path answers null, exactly like the daemon's 404.</summary>
    public readonly Dictionary<string, string> Files = [];

    /// <summary>Whether a start reaches Running (false simulates a boot failure).</summary>
    public bool StartSucceeds { get; set; } = true;

    /// <summary>VMs whose state read throws (the idle sweep's per-VM failure isolation test).</summary>
    public readonly HashSet<string> StateReadThrows = [];

    private readonly Dictionary<string, FakeVm> _vms = new();

    /// <summary>Sets a VM's state directly (the Active-VM count tests need transitional
    /// states a start/stop cycle never produces).</summary>
    public void SetVmState(string vmName, string state)
    {
        if (!_vms.TryGetValue(vmName, out var vm))
            throw new InvalidOperationException($"fake VM {vmName} does not exist");
        vm.State = state;
    }

    /// <summary>Plants a VM without the provisioning flow — the Active-VM count must see
    /// system-prefixed VMs the registry knows nothing about (orphans, foreign VMs).</summary>
    public void PlantVm(string vmName, string state) => _vms[vmName] = new FakeVm { State = state };

    public Task CreateAsync(VmPlan plan, CancellationToken cancellationToken)
    {
        CreatedPlans.Add(plan);
        // 409 semantics: a create for an existing name changes nothing — the existing VM is
        // reused (the client treats the name collision as success)
        if (_vms.ContainsKey(plan.Name))
            return Task.CompletedTask;
        var vm = new FakeVm { State = "Stopped" };
        foreach (var device in plan.Devices)
            vm.Devices[device.Name] = device;
        _vms[plan.Name] = vm;
        return Task.CompletedTask;
    }

    public Task<bool> StartAndWaitRunningAsync(string vmName, TimeSpan timeout, CancellationToken cancellationToken)
    {
        StartCalls.Add(vmName);
        if (!_vms.TryGetValue(vmName, out var vm))
            throw new IncusProvisioningException($"incus start '{vmName}': VM not found");
        if (!StartSucceeds)
            return Task.FromResult(false);
        vm.State = "Running";
        return Task.FromResult(true);
    }

    public Task<bool> StopAsync(string vmName, CancellationToken cancellationToken)
    {
        StopCalls.Add(vmName);
        if (_vms.TryGetValue(vmName, out var vm) && vm.State != "Stopped")
            vm.State = "Stopped";
        return Task.FromResult(true);
    }

    public Task<bool> DeleteAsync(string vmName, CancellationToken cancellationToken)
    {
        DeleteCalls.Add(vmName);
        _vms.Remove(vmName);
        return Task.FromResult(true);
    }

    public Task AttachDeviceAsync(string vmName, VmDevice device, CancellationToken cancellationToken)
    {
        AttachCalls.Add((vmName, device.Name));
        if (!_vms.TryGetValue(vmName, out var vm))
            throw new IncusProvisioningException($"incus device attach '{vmName}': VM not found");
        vm.Devices[device.Name] = device;
        return Task.CompletedTask;
    }

    public Task<VmSnapshot> GetVmStateAsync(string vmName, CancellationToken cancellationToken)
    {
        if (StateReadThrows.Contains(vmName))
            throw new IncusProvisioningException($"incus state '{vmName}': boom");
        return Task.FromResult(_vms.TryGetValue(vmName, out var vm) ? new VmSnapshot(vm.State) : new VmSnapshot("gone"));
    }

    public Task PushFileAsync(string vmName, string path, string content, CancellationToken cancellationToken)
    {
        PushCalls.Add((vmName, path, content));
        Files[path] = content;
        return Task.CompletedTask;
    }

    public Task<string?> ReadFileAsync(string vmName, string path, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(Files.TryGetValue(path, out var content) ? content : null);

    public Task CreateDirectoryAsync(string vmName, string path, int? uid, int? gid, string? mode, CancellationToken cancellationToken)
    {
        MkdirCalls.Add((vmName, path, uid, gid, mode));
        return Task.CompletedTask;
    }

    public Task ExecAsync(string vmName, IReadOnlyList<string> command, CancellationToken cancellationToken)
    {
        ExecCalls.Add((vmName, command));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListVmsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([.. _vms.Keys]);

    public Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>?> GetInstanceDevicesAsync(
        string vmName, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>?>(
            _vms.TryGetValue(vmName, out var vm)
                ? vm.Devices.ToDictionary(
                    d => d.Key,
                    d => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>
                    {
                        ["type"] = d.Value switch
                        {
                            VmProxyDevice => "proxy",
                            VmNicDevice => "nic",
                            VmDiskDevice => "disk",
                            _ => "unknown",
                        },
                        ["listen"] = d.Value is VmProxyDevice p ? p.ListenAddress : "",
                        ["ipv4.address"] = d.Value is VmNicDevice n ? n.Ipv4Address : "",
                    })
                : null);

    public string StateOf(string vmName) =>
        _vms.TryGetValue(vmName, out var vm) ? vm.State : "gone";

    public IReadOnlyList<VmDevice> DevicesOf(string vmName) =>
        _vms.TryGetValue(vmName, out var vm) ? [.. vm.Devices.Values] : [];
}

/// <summary>Records the consumer's VM-manager calls without touching Incus — the consumer-
/// seam fake for lifecycle expectations on tests that script the registry themselves.</summary>
public sealed class RecordingVmManager : IWorkflowVmManager
{
    public readonly List<Guid> EnsureCalls = [];
    public readonly List<(Guid WorkflowId, string RunDirName)> WorkspaceCalls = [];
    public readonly List<Guid> StopCalls = [];
    public readonly List<Guid> DestroyCalls = [];
    public int ReapCalls;
    public int IdleSweepCalls;

    /// <summary>The Active-VM count ActiveVmsAsync answers — the capacity limit's count
    /// source, scripted per test.</summary>
    public int ActiveVms { get; set; }

    /// <summary>The endpoint GetEndpointAsync answers (null = throw, the not-provisioned case).</summary>
    public VmEndpoint? Endpoint { get; set; }

    public Task EnsureRunningAsync(Guid workflowId, CancellationToken ct)
    {
        EnsureCalls.Add(workflowId);
        return Task.CompletedTask;
    }

    public Task<int> ActiveVmsAsync(CancellationToken ct) => Task.FromResult(ActiveVms);

    public Task<VmEndpoint> GetEndpointAsync(Guid workflowId, CancellationToken ct) =>
        Endpoint is { } endpoint ? Task.FromResult(endpoint) : throw new IncusProvisioningException("no VM in the run registry");

    public Task<string> EnsureWorkspaceAsync(Guid workflowId, string runDirName, CancellationToken ct)
    {
        WorkspaceCalls.Add((workflowId, runDirName));
        return Task.FromResult($"/var/lib/pi-agent/workspaces/{runDirName}");
    }

    public Task StopAsync(Guid workflowId, CancellationToken ct)
    {
        StopCalls.Add(workflowId);
        return Task.CompletedTask;
    }

    public Task DestroyAsync(Guid workflowId, CancellationToken ct)
    {
        DestroyCalls.Add(workflowId);
        return Task.CompletedTask;
    }

    public Task SweepIdleVmsAsync(TimeSpan minIdle, CancellationToken ct)
    {
        IdleSweepCalls++;
        return Task.CompletedTask;
    }

    public Task ReapOrphansAsync(CancellationToken ct)
    {
        ReapCalls++;
        return Task.CompletedTask;
    }
}

/// <summary>A fixed options monitor for directly-constructed consumers/managers — host-built
/// tests get the real reload-aware monitor from AddSettingsGroup (ADR-0011).</summary>
public sealed class FixedOptionsMonitor<T>(T options) : IOptionsMonitor<T>
{
    public T CurrentValue => options;
    public T Get(string? name) => options;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

/// <summary>
/// The Run Worker's Settings group as the committed deploy/config/settings.json carries it
/// (ADR-0011) — the tests' explicit baseline; a test overrides the members it exercises.
/// </summary>
public static class TestRunWorkerSettings
{
    public static RunWorkerOptions CommittedGroup() => new()
    {
        AgentNetwork = "pi-agent-net",
        CallbackBaseUrl = "http://app-host:8080",
        ImageTag = "latest",
        RunTimeoutSeconds = 4 * 3600,
        StopGraceSeconds = 60,
        ContainerUserId = 1000,
        IdleSweepSeconds = 60,
        IdleVmStopMinutes = 10,
        // the merged group: the provisioning plane lives in the same settings file —
        // the committed bind targets and posture, the stub levers and the callback port
        WorkspaceRoot = "/var/lib/pi-agent/runs",
        WorkspaceHostRoot = "/var/lib/pi-agent/runs",
        SecretsDir = "/etc/pi-agent/secrets",
        SecretsHostDir = "/etc/pi-agent/secrets",
        ProvisionMode = ProvisionMode.Incus,
        StubBehavior = "succeed",
        StubSpecApproval = false,
        IncusCallbackPort = 8080,
    };

    /// <summary>The committed group with the test's overrides applied.</summary>
    public static RunWorkerOptions Group(params Action<RunWorkerOptions>[] overrides)
    {
        var options = CommittedGroup();
        foreach (var apply in overrides)
            apply(options);
        return options;
    }

    /// <summary>The pinned provisioning snapshot the compose wiring carries (the direct
    /// posture, the direct-mode bind targets), with the test's overrides applied.</summary>
    public static RunWorkerOptions Env(params Action<RunWorkerOptions>[] overrides)
    {
        var options = new RunWorkerOptions
        {
            WorkspaceRoot = "/var/lib/pi-agent/runs",
            SecretsDir = "/etc/pi-agent/secrets",
            ProvisionMode = ProvisionMode.Direct,
            StubBehavior = "succeed",
            StubSpecApproval = false,
            IncusCallbackPort = 8080,
        };
        foreach (var apply in overrides)
            apply(options);
        return options;
    }
}
