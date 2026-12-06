using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.RunWorker.Docker;

namespace PiAgent.RunWorker.Incus;

/// <summary>
/// The Incus VM's lifecycle on the consumer seam (ADR-0010): one VM per Workflow — created
/// on the workflow's first `run_scheduled` (named by the Workflow GUID), stopped when a Run
/// settles, started again on the workflow's next Run (`/resume` and every fresh Run of the
/// same workflow), destroyed when the Workflow closes or is cancelled, orphans reaped at
/// worker startup by comparing existing VMs against the registry. The VM name and daemon
/// port live in the run registry (`orch_vm`), so stop/inspect/reconnect survive worker
/// restarts. Provisioning is idempotent-guarded like container provisioning: a crashed
/// attempt converges on retry (create 409 = reuse; registry row missing → devices
/// re-attached and re-recorded), never a wedge, never a duplicate — the Workflow-GUID-keyed
/// name makes duplicates impossible. In `direct` mode the consumer holds
/// <see cref="NullWorkflowVmManager"/>: direct behavior is untouched.
/// </summary>
public interface IWorkflowVmManager
{
    /// <summary>The workflow's VM exists, carries its devices and is Running. Safe to call
    /// on every Run of the workflow: existing VMs are started, not recreated.</summary>
    Task EnsureRunningAsync(Guid workflowId, CancellationToken ct);
    /// <summary>Stops the workflow's VM — the Run-settled posture (idempotent: a VM the
    /// registry does not know is left alone; an already-stopped one stays stopped).</summary>
    Task StopAsync(Guid workflowId, CancellationToken ct);
    /// <summary>Destroys the workflow's VM (Workflow close/cancel) and forgets its registry row.</summary>
    Task DestroyAsync(Guid workflowId, CancellationToken ct);
    /// <summary>Worker startup reap: Incus VMs with the system's name prefix that the
    /// registry does not know are destroyed — leftovers of crashed provisioning.</summary>
    Task ReapOrphansAsync(CancellationToken ct);
}

/// <summary>Direct mode's VM manager: every posture change is a no-op — direct behavior is
/// unchanged (ADR-0010: the switch keeps CI and stub runs Incus-free).</summary>
public sealed class NullWorkflowVmManager : IWorkflowVmManager
{
    public static readonly NullWorkflowVmManager Instance = new();

    public Task EnsureRunningAsync(Guid workflowId, CancellationToken ct) => Task.CompletedTask;
    public Task StopAsync(Guid workflowId, CancellationToken ct) => Task.CompletedTask;
    public Task DestroyAsync(Guid workflowId, CancellationToken ct) => Task.CompletedTask;
    public Task ReapOrphansAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>The one VM name shape: `pi-vm-` + the Workflow GUID (the Workflow GUID keys the
/// VM's identity, GLOSSARY "Workflow GUID"; the `pi-` prefix marks the system's instances).</summary>
public static class WorkflowVm
{
    public const string NamePrefix = "pi-vm-";

    public static string Name(Guid workflowId) => $"{NamePrefix}{workflowId:N}";
}

public sealed class WorkflowVmManager(
    IVmProvisioner vm,
    RunRegistryStore registryStore,
    IOptions<IncusOptions> incusOptions,
    IOptions<RunWorkerOptions> runOptions,
    ILogger<WorkflowVmManager> logger) : IWorkflowVmManager
{
    private readonly IncusOptions _incus = incusOptions.Value;

    public async Task EnsureRunningAsync(Guid workflowId, CancellationToken ct)
    {
        var vmName = WorkflowVm.Name(workflowId);
        var registered = await registryStore.GetVmAsync(workflowId, ct);
        // the daemon port is stable per workflow: allocated once, then read back from the
        // registry on every later Run (stop/inspect/reconnect survive worker restarts)
        var port = registered?.Port ?? await AllocateDaemonPortAsync(ct);
        // the host-side listen address (the bridge IP) and the VM's pinned static address
        // (derived from the port) — Incus's NAT-proxy semantics for VMs: nat is mandatory,
        // the connect target must be a static IPv4 of the instance, and host-loopback is
        // never forwarded, so the daemon endpoint is tcp://{bridge}:{port}, not 127.0.0.1
        var networkIpv4 = await vm.GetNetworkIpv4Async(_incus.BridgeNetwork, ct);
        var bridgeIp = BridgeHostIp(networkIpv4);
        var vmIp = VmAddress(networkIpv4!, port);
        var snapshot = await vm.GetVmStateAsync(vmName, ct);
        if (snapshot.State == "gone" || registered is null)
        {
            // create is idempotent-guarded (409 = the name exists → reuse): a crashed
            // provisioning attempt converges on retry — same name, same port, no duplicate.
            // Devices are re-attached (a same-name attach replaces a drifted device), so a
            // VM recovered without its registry row repairs itself, never destroys its cache.
            await vm.CreateAsync(BuildPlan(vmName, bridgeIp, vmIp, port), ct);
            foreach (var device in Devices(bridgeIp, vmIp, port))
                await vm.AttachDeviceAsync(vmName, device, ct);
        }

        if (!await vm.StartAndWaitRunningAsync(vmName, TimeSpan.FromSeconds(_incus.VmStartTimeoutSeconds), ct))
            throw new IncusProvisioningException($"VM {vmName} did not reach Running");
        await registryStore.UpsertVmAsync(new VmEntry(workflowId, vmName, port), ct);
        logger.LogInformation("workflow {workflow}: VM {vm} running, daemon on tcp://{bridge}:{port}", workflowId, vmName, bridgeIp, port);
    }

    public async Task StopAsync(Guid workflowId, CancellationToken ct)
    {
        var registered = await registryStore.GetVmAsync(workflowId, ct);
        if (registered is null)
            return; // the workflow has no VM (direct runs, or nothing provisioned yet)
        await vm.StopAsync(registered.Name, ct);
        logger.LogInformation("workflow {workflow}: VM {vm} stopped", workflowId, registered.Name);
    }

    public async Task DestroyAsync(Guid workflowId, CancellationToken ct)
    {
        var registered = await registryStore.GetVmAsync(workflowId, ct);
        if (registered is null)
            return; // nothing to destroy
        await vm.DeleteAsync(registered.Name, ct);
        await registryStore.DeleteVmAsync(workflowId, ct);
        logger.LogInformation("workflow {workflow}: VM {vm} destroyed", workflowId, registered.Name);
    }

    public async Task ReapOrphansAsync(CancellationToken ct)
    {
        var registeredIds = (await registryStore.ListVmsAsync(ct)).Select(entry => entry.WorkflowId).ToHashSet();
        var orphans = (await vm.ListVmsAsync(ct))
            .Where(name => name.StartsWith(WorkflowVm.NamePrefix, StringComparison.Ordinal))
            .Where(name => Guid.TryParseExact(name[WorkflowVm.NamePrefix.Length..], "N", out _))
            .Where(name => !registeredIds.Contains(new Guid(name[WorkflowVm.NamePrefix.Length..])))
            .ToList();
        foreach (var orphan in orphans)
        {
            logger.LogInformation("reaping orphan VM {vm} (not in the run registry)", orphan);
            await vm.DeleteAsync(orphan, ct);
        }
    }

    /// <summary>The VM's devices (ADR-0010): the host run-tree root and secrets directory as
    /// disk devices at their existing absolute paths (bind semantics stay byte-identical —
    /// the VM's daemon resolves the same bind sources), a nic pinning the VM's static IPv4
    /// on the bridge, and the NAT proxy device publishing the VM's Docker daemon on the
    /// allocated `tcp:{bridge}:{port}` (Incus VM proxies are NAT-only; the connect target
    /// must be the instance's static IPv4, and host-loopback is never forwarded).</summary>
    internal IReadOnlyList<VmDevice> Devices(string bridgeIp, string vmIp, int port)
    {
        var devices = new List<VmDevice>
        {
            new VmProxyDevice("docker-daemon", $"tcp:{bridgeIp}:{port}", $"tcp:{vmIp}:2375"),
            new VmNicDevice("eth0", _incus.BridgeNetwork, vmIp),
            new VmDiskDevice("runs", WorkspaceHostRoot, WorkspaceHostRoot),
        };
        if (SecretsHostDir.Length > 0)
            devices.Add(new VmDiskDevice("secrets", SecretsHostDir, SecretsHostDir));
        return devices;
    }

    internal VmPlan BuildPlan(string vmName, string bridgeIp, string vmIp, int port) =>
        new(vmName, _incus.BaseImageFingerprint, Devices(bridgeIp, vmIp, port));

    /// <summary>The host-side IPv4 of the managed bridge network — `a.b.c.d/plen` → `a.b.c.d`.
    /// A bridge without an IPv4 address cannot host NAT proxies (the listen side has no
    /// address) — incus mode is misconfigured and fails closed here.</summary>
    private string BridgeHostIp(string? networkIpv4)
    {
        if (networkIpv4 is null || !networkIpv4.Contains('.'))
            throw new IncusProvisioningException(
                $"bridge network '{_incus.BridgeNetwork}' has no IPv4 address (networkIpv4: {networkIpv4 ?? "unset"}) — VMs cannot be provisioned");
        return networkIpv4.Split('/')[0];
    }

    /// <summary>The VM's pinned address, derived from its daemon port — one derivation, two
    /// unique facts: ports are unique per workflow (registry-backed allocation), so the last
    /// octets are too. The offset keeps clear of the bridge gateway (x.1) and broadcast
    /// (x.255); Incus turns a nic's pinned address into a static dnsmasq lease, so dynamic
    /// leases cannot take it. The daemon port range must fit the mapping's 245-wide modulus.</summary>
    private string VmAddress(string networkIpv4, int port)
    {
        var ip = BridgeHostIp(networkIpv4);
        var lastDot = ip.LastIndexOf('.');
        return ip[..(lastDot + 1)] + (10 + port % 245);
    }

    /// <summary>The host paths the VM's daemon must resolve identically to the container
    /// binds: the configured absolute host roots, defaulting to the worker's own view when
    /// the explicit host path is unset (same directory when the worker runs on the host).</summary>
    private string WorkspaceHostRoot =>
        System.IO.Path.GetFullPath(
            runOptions.Value.WorkspaceHostRoot.Length > 0 ? runOptions.Value.WorkspaceHostRoot : runOptions.Value.WorkspaceRoot);

    private string SecretsHostDir =>
        runOptions.Value.SecretsHostDir.Length > 0 ? runOptions.Value.SecretsHostDir : runOptions.Value.SecretsDir;

    /// <summary>A free host port for the daemon proxy: ports already claimed — by the
    /// registry's rows and by existing VMs outside the registry (a crashed provisioning left
    /// a VM whose pinned VM address derives from its port; an unclaimed port would
    /// double-book the IP) — are skipped, then candidates are probed with a real bind, the
    /// only honest answer to "is the port free on this host".</summary>
    private async Task<int> AllocateDaemonPortAsync(CancellationToken ct)
    {
        if (_incus.DaemonPortRange is < 1 or > 245)
            throw new IncusProvisioningException($"DaemonPortRange {_incus.DaemonPortRange} out of range 1..245 — the VM address mapping needs a 245-wide modulus");
        var registered = await registryStore.ListVmsAsync(ct);
        var claimed = registered.Select(entry => entry.Port).ToHashSet();
        var registeredNames = registered.Select(entry => entry.Name).ToHashSet();
        foreach (var existing in await vm.ListVmsAsync(ct))
        {
            if (!existing.StartsWith(WorkflowVm.NamePrefix, StringComparison.Ordinal) || registeredNames.Contains(existing))
                continue; // the registry already speaks for it (or it is not ours)
            var devices = await vm.GetInstanceDevicesAsync(existing, ct);
            var port = devices is null ? null : ProxyPort(devices);
            if (port is { } p)
                claimed.Add(p);
        }
        for (var port = _incus.DaemonPortBase; port < _incus.DaemonPortBase + _incus.DaemonPortRange; port++)
        {
            if (claimed.Contains(port))
                continue;
            try
            {
                using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                probe.Start();
                probe.Stop();
                return port;
            }
            catch (System.Net.Sockets.SocketException)
            {
                // a host listener already holds the port — next candidate
            }
        }
        throw new IncusProvisioningException(
            $"no free daemon port in {_incus.DaemonPortBase}..{_incus.DaemonPortBase + _incus.DaemonPortRange - 1}");
    }

    /// <summary>An existing VM's daemon-proxy port, parsed from its devices block; null when
    /// the proxy device is absent or malformed.</summary>
    private static int? ProxyPort(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> devices)
    {
        if (!devices.TryGetValue("docker-daemon", out var proxy)
            || !proxy.TryGetValue("listen", out var listen))
            return null;
        // listen is `tcp:<bridge>:<port>`; the trailing segment is the port
        var segments = listen.Split(':');
        return segments.Length is 3 && int.TryParse(segments[2], out var port) ? port : null;
    }
}

/// <summary>Worker-startup reaper (ADR-0010): destroys Incus VMs the run registry does not
/// know — leftovers of crashed provisioning between VM creation and the registry upsert.
/// Incus mode only; the direct posture has no VMs to reap.</summary>
public sealed class VmStartupReaper(IWorkflowVmManager vmManager) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => vmManager.ReapOrphansAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
