using PiAgent.RunWorker.Docker;
using PiAgent.RunWorker.Incus;

namespace PiAgent.RunWorker.Tests;

/// <summary>Records the provisioning calls the consumer makes; never talks to Docker.</summary>
public sealed class RecordingProvisioner : IContainerProvisioner
{
    public ContainerPlan? LastPlan { get; private set; }
    public int StopCalls { get; private set; }
    public bool ImageExists { get; set; } = true;
    public int ImageChecks { get; private set; }
    public string? LastCheckedImage { get; private set; }

    /// <summary>The snapshot the next GetContainerStateAsync returns (watchdog tests).</summary>
    public ContainerSnapshot NextSnapshot { get; set; } = new("running", null, null, null);

    public Task<string?> CreateContainerAsync(ContainerPlan plan, CancellationToken cancellationToken)
    {
        LastPlan = plan;
        return Task.FromResult<string?>("container-1");
    }

    public Task<bool> StartAndWaitRunningAsync(string container, TimeSpan timeout, CancellationToken cancellationToken) =>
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

    /// <summary>Whether a start reaches Running (false simulates a boot failure).</summary>
    public bool StartSucceeds { get; set; } = true;

    /// <summary>The managed bridge network's IPv4 (null = unset bridge, the misconfigured case).</summary>
    public string? NetworkIpv4 { get; set; } = "10.154.34.1/24";

    private readonly Dictionary<string, FakeVm> _vms = new();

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

    public Task<VmSnapshot> GetVmStateAsync(string vmName, CancellationToken cancellationToken) =>
        Task.FromResult(_vms.TryGetValue(vmName, out var vm) ? new VmSnapshot(vm.State) : new VmSnapshot("gone"));

    public Task<IReadOnlyList<string>> ListVmsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([.. _vms.Keys]);

    public Task<string?> GetNetworkIpv4Async(string network, CancellationToken cancellationToken) =>
        Task.FromResult(network == "incusbr0" ? NetworkIpv4 : null);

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
    public readonly List<Guid> StopCalls = [];
    public readonly List<Guid> DestroyCalls = [];
    public int ReapCalls;

    public Task EnsureRunningAsync(Guid workflowId, CancellationToken ct)
    {
        EnsureCalls.Add(workflowId);
        return Task.CompletedTask;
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

    public Task ReapOrphansAsync(CancellationToken ct)
    {
        ReapCalls++;
        return Task.CompletedTask;
    }
}
