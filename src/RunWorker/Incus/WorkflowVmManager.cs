using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Platform.Http;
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
    /// <summary>The workflow VM's address facts an incus-mode Run needs (ADR-0010): the daemon
    /// endpoint the registry's port keys (the provisioning client), the VM's pinned address
    /// (the agent container's DOCKER_HOST) and the bridge gateway (the callback base). Resolves
    /// the registry row — call it only after EnsureRunningAsync has provisioned the VM.</summary>
    Task<VmEndpoint> GetEndpointAsync(Guid workflowId, CancellationToken ct);
    /// <summary>Ensures the Run's VM-internal workspace directory exists (incus mode) and
    /// returns the VM-internal path the container's /workspace binds from. The workspace
    /// lives on the VM's own ext4 — keyed by the Run's provisioning name — never on the
    /// host run-tree share, whose virtiofs transport does not support mmap and breaks
    /// MSBuild's assembly resolution (ticket #86, OBS-11). Created owned by the container
    /// user from birth (the files API carries the ownership), so no exec/chown is needed.
    /// Call it only after <see cref="EnsureRunningAsync"/> has provisioned the VM.</summary>
    Task<string> EnsureWorkspaceAsync(Guid workflowId, string runDirName, CancellationToken ct);
    /// <summary>Stops the workflow's VM — the Run-settled posture (idempotent: a VM the
    /// registry does not know is left alone; an already-stopped one stays stopped).</summary>
    Task StopAsync(Guid workflowId, CancellationToken ct);
    /// <summary>Destroys the workflow's VM (Workflow close/cancel) and forgets its registry row.</summary>
    Task DestroyAsync(Guid workflowId, CancellationToken ct);
    /// <summary>Worker startup reap: Incus VMs with the system's name prefix that the
    /// registry does not know are destroyed — leftovers of crashed provisioning.</summary>
    Task ReapOrphansAsync(CancellationToken ct);
    /// <summary>The idle VM sweep (ticket #111): the periodic safety net that stops RUNNING
    /// registry-known VMs whose workflow has no in-flight run — the leak paths the
    /// settle-stops (ticket #98) cannot cover (deploy drift, a park with a dead worker, a
    /// lost settle). Idempotent stop only: no destroy, no registry writes; the next Run
    /// (`/resume` or a fresh claim) starts the same VM back with its Docker cache intact.</summary>
    Task SweepIdleVmsAsync(TimeSpan minIdle, CancellationToken ct);
    /// <summary>How many **Active VMs** exist right now (GLOSSARY; ADR-0010 amendment #106):
    /// the system-prefixed instances Reading or still starting, counted LIVE from the
    /// daemon — never from the run registry, whose cached status drifts across a crashed
    /// worker and which never knows orphaned VMs. The VM capacity limit's count source.
    /// </summary>
    Task<int> ActiveVmsAsync(CancellationToken ct);
}

/// <summary>The instance states that hold a slot of the VM capacity limit (ticket #106).
/// Running is the normal active state; the transitional start states (Starting/Started/
/// Restoring) hold a slot so two sequential claims cannot both pass the ceiling while a
/// VM boots. Frozen holds one too — a suspended VM's memory stays allocated, exactly the
/// resource the limit guards — and Stopped, Error and gone hold none. The set is
/// deliberately broader than the spec's "Running or starting": every extra state errs
/// safe (an over-counted slot only delays a Run, an under-counted one freezes the
/// machine — the failure the limit exists to prevent).</summary>
internal static class ActiveVmStates
{
    public static bool IsActive(string state) =>
        state is "Running" or "Started" or "Starting" or "Restoring" or "Frozen";
}

/// <summary>Direct mode's VM manager: every posture change is a no-op — direct behavior is
/// unchanged (ADR-0010: the switch keeps CI and stub runs Incus-free).</summary>
public sealed class NullWorkflowVmManager : IWorkflowVmManager
{
    public static readonly NullWorkflowVmManager Instance = new();

    public Task EnsureRunningAsync(Guid workflowId, CancellationToken ct) => Task.CompletedTask;
    public Task<int> ActiveVmsAsync(CancellationToken ct) => Task.FromResult(0);
    public Task<VmEndpoint> GetEndpointAsync(Guid workflowId, CancellationToken ct) =>
        throw new InvalidOperationException("direct mode resolves no VM endpoints");
    public Task<string> EnsureWorkspaceAsync(Guid workflowId, string runDirName, CancellationToken ct) =>
        throw new InvalidOperationException("direct mode provisions no VM workspaces");
    public Task StopAsync(Guid workflowId, CancellationToken ct) => Task.CompletedTask;
    public Task DestroyAsync(Guid workflowId, CancellationToken ct) => Task.CompletedTask;
    public Task ReapOrphansAsync(CancellationToken ct) => Task.CompletedTask;
    public Task SweepIdleVmsAsync(TimeSpan minIdle, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>The one VM name shape: `pi-vm-` + the Workflow GUID (the Workflow GUID keys the
/// VM's identity, GLOSSARY "Workflow GUID"; the `pi-` prefix marks the system's instances).</summary>
public static class WorkflowVm
{
    public const string NamePrefix = "pi-vm-";

    public static string Name(Guid workflowId) => $"{NamePrefix}{workflowId:N}";
}

/// <summary>The three address facts one VM's devices are built from: the bridge's host-side
/// listen IP, the VM's pinned static address, and the allocated daemon port.</summary>
internal sealed record VmAddresses(string BridgeIp, string VmIp, int Port);

/// <summary>The address facts one incus-mode Run needs (ADR-0010, resolved from the run
/// registry + the managed bridge): the daemon endpoint the registry's port keys (the NAT
/// proxy's listen, `tcp://{bridge-gateway}:{port}`), the VM's pinned static address (the
/// agent container's DOCKER_HOST — its daemon is reachable there from inside the VM), and
/// the bridge gateway (the app host's published HTTP surface, the callback base).</summary>
public sealed record VmEndpoint(string BridgeIp, int Port, string VmIp, int DockerDaemonPort)
{
    /// <summary>The agent container's daemon handle: inside the VM the daemon listens on
    /// 0.0.0.0:<DockerDaemonPort> (Incus:DockerDaemonPort) and the VM's pinned address
    /// delivers there (unsecured TCP is acceptable — the VM's single tenant is that agent
    /// itself, ADR-0010).</summary>
    public string DockerHost => $"tcp://{VmIp}:{DockerDaemonPort}";
}

public sealed class WorkflowVmManager(
    IVmProvisioner vm,
    IVmDaemonProbe daemonProbe,
    RunRegistryStore registryStore,
    IOptions<IncusOptions> incusOptions,
    IOptions<RunWorkerOptions> pinnedOptions,
    IOptionsMonitor<RunWorkerOptions> runOptions,
    ILogger<WorkflowVmManager> logger) : IWorkflowVmManager
{
    private readonly IncusOptions _incus = incusOptions.Value;
    // the provisioning plane's paths — the pinned registration snapshot, never the
    // reload-aware monitor (ADR-0010: the posture and its bind sources must not move mid-run)
    private readonly RunWorkerOptions _env = pinnedOptions.Value;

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
        // never forwarded, so the daemon endpoint is tcp://{bridge}:{port}, not 127.0.0.1.
        // The bridge IP is configuration (compose's INCUS_BRIDGE_IP): a restricted
        // certificate sees a redacted network config (ticket #92, observed on 6.0.7).
        var bridgeIp = BridgeHostIp(_incus.BridgeIp);
        var addresses = new VmAddresses(bridgeIp, VmIpFromPort(bridgeIp, port), port);
        var snapshot = await vm.GetVmStateAsync(vmName, ct);
        if (snapshot.State == "gone" || registered is null)
        {
            // create is idempotent-guarded (409 = the name exists → reuse): a crashed
            // provisioning attempt converges on retry — same name, same port, no duplicate.
            // Devices are re-attached (a same-name attach replaces a drifted device), so a
            // VM recovered without its registry row repairs itself, never destroys its cache.
            await vm.CreateAsync(BuildPlan(vmName, addresses), ct);
            foreach (var device in Devices(addresses))
                await vm.AttachDeviceAsync(vmName, device, ct);
        }

        if (!await vm.StartAndWaitRunningAsync(vmName, TimeSpan.FromSeconds(_incus.VmStartTimeoutSeconds), ct))
            throw new IncusProvisioningException($"VM {vmName} did not reach Running");
        await EnsureDaemonAsync(vmName, addresses, ct);
        await registryStore.UpsertVmAsync(new VmEntry(workflowId, vmName, addresses.Port), ct);
        logger.LogInformation("workflow {workflow}: VM {vm} running, daemon on tcp://{bridge}:{port}", workflowId, vmName, addresses.BridgeIp, addresses.Port);
    }

    /// <summary>The Run's workspace directory on the VM's own ext4 (incus mode): created
    /// through the files API owned by the container user from birth (mkdir + chown in one
    /// call — exec surfaces no exit code, so ownership-by-creation is the reliable shape),
    /// keyed by the Run's provisioning name like the host run tree. Idempotent: existing is
    /// success — a retried Run converges; per-Run leftovers die with the Workflow's VM.</summary>
    public async Task<string> EnsureWorkspaceAsync(Guid workflowId, string runDirName, CancellationToken ct)
    {
        var vmName = WorkflowVm.Name(workflowId);
        var root = _incus.WorkspaceRoot.TrimEnd('/');
        var dir = $"{root}/{runDirName}";
        var uid = checked((int)runOptions.CurrentValue.ContainerUserId);
        // the files API's mkdir is single-level and answers 404 on a missing parent — a
        // fresh VM carries none of the workspace root's ancestors (the disk devices carve
        // their own absolute paths — observed live, ticket #100's acceptance run), so the
        // chain is created explicitly; mkdir on an existing directory answers success, so
        // this stays idempotent. Ancestors stay root-owned; the root and the Run's own
        // directory keep the container user's ownership.
        var segments = root.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        foreach (var segment in segments.Take(segments.Length - 1)) // the root itself keeps the owned create below
        {
            current = $"{current}/{segment}";
            await vm.CreateDirectoryAsync(vmName, current, null, null, null, ct);
        }
        await vm.CreateDirectoryAsync(vmName, root, uid, uid, "0755", ct);
        await vm.CreateDirectoryAsync(vmName, dir, uid, uid, "0755", ct);
        logger.LogInformation("workflow {workflow}: VM workspace {dir} ensured (uid {uid})", workflowId, dir, uid);
        return dir;
    }

    public async Task<VmEndpoint> GetEndpointAsync(Guid workflowId, CancellationToken ct)
    {
        var registered = await registryStore.GetVmAsync(workflowId, ct)
            ?? throw new IncusProvisioningException(
                $"workflow {workflowId}: no VM in the run registry — incus provisioning never completed");
        var bridgeIp = BridgeHostIp(_incus.BridgeIp);
        return new VmEndpoint(bridgeIp, registered.Port, VmIpFromPort(bridgeIp, registered.Port), _incus.DockerDaemonPort);
    }

    /// <summary>
    /// The VM daemon's configuration, pushed into the VM (ticket #85's image-delivery decision,
    /// owner-approved): the local registry mirror (daemon.json) and the tcp://0.0.0.0:2375
    /// listener (a systemd drop-in — ADR-0010's VM contract). The azh-run-base image bakes
    /// both (deploy/incus/images/install-azh-run-base.sh), so this is normally a no-op
    /// compare; the push + docker-restart path is drift repair (docs/run-worker.md,
    /// "Image delivery into the VM daemon" — the single prose home for the rationale).
    /// Idempotent: the files are read back and
    /// compared, and only drift is pushed — a docker restart (which would stop the
    /// workflow's cached containers) happens only then.
    /// </summary>
    private async Task EnsureDaemonAsync(string vmName, VmAddresses addresses, CancellationToken ct)
    {
        var drift = false;
        if (await vm.ReadFileAsync(vmName, DaemonJsonPath, ct) != DaemonJson(addresses.BridgeIp))
        {
            await vm.PushFileAsync(vmName, DaemonJsonPath, DaemonJson(addresses.BridgeIp), ct);
            drift = true;
        }
        if (await vm.ReadFileAsync(vmName, DaemonDropInPath, ct) != DaemonDropIn(_incus.DockerDaemonPort))
        {
            await vm.CreateDirectoryAsync(vmName, DaemonDropInDir, null, null, null, ct);
            await vm.PushFileAsync(vmName, DaemonDropInPath, DaemonDropIn(_incus.DockerDaemonPort), ct);
            drift = true;
        }
        if (!drift)
            return;

        await vm.ExecAsync(vmName, ["systemctl", "daemon-reload"], ct);
        await vm.ExecAsync(vmName, ["systemctl", "restart", "docker"], ct);
        await WaitForDaemonAsync(addresses, ct);
        logger.LogInformation("workflow VM {vm}: daemon config (registry mirror {mirror}, tcp listener) applied",
            vmName, $"http://{addresses.BridgeIp}:{_incus.RegistryPort}");
    }

    /// <summary>The docker restart's completion check: the daemon endpoint answers /_ping.
    /// Exec surfaces no exit code without a websocket, so the effect is the verification.</summary>
    private async Task WaitForDaemonAsync(VmAddresses addresses, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(_incus.DaemonRestartTimeoutSeconds);
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await daemonProbe.PingAsync(addresses.BridgeIp, addresses.Port, ct))
                return;
            await Task.Delay(TimeSpan.FromSeconds(_incus.DaemonPollIntervalSeconds), ct);
        }
        throw new IncusProvisioningException(
            $"VM daemon on tcp://{addresses.BridgeIp}:{addresses.Port} did not answer /_ping within {timeout.TotalSeconds:0.#}s of the config restart");
    }

    internal const string DaemonJsonPath = "/etc/docker/daemon.json";
    internal const string DaemonDropInDir = "/etc/systemd/system/docker.service.d";

    /// <summary>The drop-in's full path — the settings-file name (Incus:DaemonDropInName)
    /// under the fixed directory. The base image bakes the same name (the build script
    /// reads the same key), so the ensure's read-back compare sees the baked file.</summary>
    internal string DaemonDropInPath => DaemonDropInDir + "/" + _incus.DaemonDropInName;

    /// <summary>The daemon.json mirror block: the host's local registry as the pull-through
    /// mirror (HTTP — marked insecure), so `agent-<profile>:latest` (a Docker Hub-shaped
    /// reference) pulls transparently at container create (owner decision, ticket #85).</summary>
    internal string DaemonJson(string bridgeIp) =>
        $"{{\"registry-mirrors\": [\"http://{bridgeIp}:{_incus.RegistryPort}\"], \"insecure-registries\": [\"{bridgeIp}:{_incus.RegistryPort}\"]}}";

    /// <summary>The systemd drop-in adding the TCP listener to the stock dockerd ExecStart
    /// (the mirror's daemon.json must not carry `hosts`, which conflicts with socket activation).
    /// The listener port is Incus:DockerDaemonPort — the same key the base image's install
    /// script bakes, so the drift repair's read-back compare sees the baked file. A
    /// base-image change to the stock ExecStart means updating this string too.</summary>
    internal static string DaemonDropIn(int dockerDaemonPort) => $"""
        [Service]
        ExecStart=
        ExecStart=/usr/bin/dockerd -H fd:// -H tcp://0.0.0.0:{dockerDaemonPort} --containerd=/run/containerd/containerd.sock
        """;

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
        // the daemon refuses a delete of a Running instance (400 "Instance is running"
        // — observed live): a workflow closed mid-Run leaves its VM Running, so the
        // destroy stops first. Idempotent: a settled workflow's VM is already stopped.
        await vm.StopAsync(registered.Name, ct);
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

    /// <summary>The idle VM sweep (ticket #111): stop every RUNNING registry-known VM whose
    /// workflow has no in-flight run and whose idle anchor (last settle, or the registry
    /// row's creation for a workflow with no runs at all) is older than `minIdle`. The
    /// leak paths the settle-stops cannot cover — a stale worker binary that never
    /// learned them, a parked workflow with a dead worker, a settle that never landed.
    /// Deliberately narrower than the startup reap: the registry-known VM is the
    /// system's own, so it is only ever STOPPED (the idle posture of #98), never
    /// destroyed. One VM's substrate failure is caught per entry (the
    /// RunWatchdog.SweepAsync pattern) so the sweep stays blind to nothing.</summary>
    public async Task SweepIdleVmsAsync(TimeSpan minIdle, CancellationToken ct)
    {
        foreach (var entry in await registryStore.ListVmsAsync(ct))
        {
            try
            {
                // an in-flight run owns the VM: never stop under it (the claim guard —
                // checked first, before any Incus call)
                if (await registryStore.HasUnfinishedRunsAsync(entry.WorkflowId, ct))
                    continue;
                var snapshot = await vm.GetVmStateAsync(entry.Name, ct);
                if (snapshot.State is not "Running")
                    continue; // stopped (the normal posture), transitional (#106's ActiveVmStates) or gone

                var idleSince = await registryStore.LastSettledAtAsync(entry.WorkflowId, ct)
                                ?? entry.CreatedAt;
                if (idleSince is null || DateTime.UtcNow - idleSince < minIdle)
                    continue;

                // re-check after the minutes-scale decision: a claim that landed in between
                // (VM start → registry row is a seconds-wide window, the threshold is
                // minutes) must not lose its substrate
                if (await registryStore.HasUnfinishedRunsAsync(entry.WorkflowId, ct))
                    continue;
                await StopAsync(entry.WorkflowId, ct);
                logger.LogInformation("workflow {workflow}: idle VM {vm} stopped (no run since {t})",
                    entry.WorkflowId, entry.Name, idleSince);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "idle sweep for VM {vm} failed — next tick retries it", entry.Name);
            }
        }
    }

    /// <summary>The Active VM count (ADR-0010 amendment #106): every system-prefixed VM's
    /// state, read live per candidate — the orphan-including truth the capacity limit
    /// admits against. The count runs inside the strictly sequential consumer loop, so two
    /// claims can never both pass it.</summary>
    public async Task<int> ActiveVmsAsync(CancellationToken ct)
    {
        var names = (await vm.ListVmsAsync(ct))
            .Where(name => name.StartsWith(WorkflowVm.NamePrefix, StringComparison.Ordinal));
        var active = 0;
        foreach (var name in names)
        {
            if (ActiveVmStates.IsActive((await vm.GetVmStateAsync(name, ct)).State))
                active++;
        }
        return active;
    }

    /// <summary>The VM's devices (ADR-0010): the host run-tree root and secrets directory as
    /// disk devices at their existing absolute paths (the Worker's provisioning plane —
    /// session/logs/spool/input.json/secrets — resolves byte-identically; the workspace
    /// alone moved onto the VM's ext4, see EnsureWorkspaceAsync), a nic pinning the VM's
    /// static IPv4 on the bridge, and the NAT proxy device publishing the VM's Docker
    /// daemon on the allocated `tcp:{bridge}:{port}` (Incus VM proxies are NAT-only; the
    /// connect target must be the instance's static IPv4, and host-loopback is never
    /// forwarded).</summary>
    internal IReadOnlyList<VmDevice> Devices(VmAddresses addresses)
    {
        var (bridgeIp, vmIp, port) = addresses;
        var devices = new List<VmDevice>
        {
            new VmProxyDevice("docker-daemon", $"tcp:{bridgeIp}:{port}", $"tcp:{vmIp}:{_incus.DockerDaemonPort}"),
            new VmNicDevice("eth0", _incus.BridgeNetwork, vmIp),
            new VmDiskDevice("runs", WorkspaceHostRoot, WorkspaceHostRoot),
        };
        if (SecretsHostDir.Length > 0)
            devices.Add(new VmDiskDevice("secrets", SecretsHostDir, SecretsHostDir));
        return devices;
    }

    /// <summary>The create plan: the pinned base image, the devices, and the VM's resource
    /// limits from configuration (`Incus:VmCpu` / `Incus:VmMemory`, ticket #100 — an
    /// unbounded default-profile VM froze under a heavy build inside it). The limits ride
    /// the create payload only: an existing VM is never re-configured, so a manual
    /// `incus config set` wins until the VM is destroyed and re-created from the plan.</summary>
    internal VmPlan BuildPlan(string vmName, VmAddresses addresses) =>
        new(vmName, _incus.BaseImageFingerprint, Devices(addresses), new Dictionary<string, string>
        {
            ["limits.cpu"] = _incus.VmCpu.ToString(),
            ["limits.memory"] = _incus.VmMemory,
        });

    /// <summary>The host-side IPv4 of the managed bridge network, from configuration —
    /// `Incus:BridgeIp` (compose's INCUS_BRIDGE_IP), optional `a.b.c.d/plen` prefix spelling
    /// stripped. A bridge without an IPv4 address cannot host NAT proxies (the listen side
    /// has no address) — incus mode is misconfigured and fails closed here.</summary>
    private string BridgeHostIp(string configuredBridgeIp)
    {
        if (configuredBridgeIp is null || !configuredBridgeIp.Contains('.'))
            throw new IncusProvisioningException(
                $"bridge IP not configured (set {IncusOptions.SectionName}:{nameof(IncusOptions.BridgeIp)} to the managed bridge's host-side IPv4) — VMs cannot be provisioned");
        return configuredBridgeIp.Split('/')[0];
    }

    /// <summary>The VM's pinned address, derived from its daemon port — one derivation, two
    /// unique facts: ports are unique per workflow (registry-backed allocation), so the last
    /// octets are too. The offset keeps clear of the bridge gateway (x.1) and broadcast
    /// (x.255); Incus turns a nic's pinned address into a static dnsmasq lease, so dynamic
    /// leases cannot take it. The daemon port range must fit the mapping's 245-wide modulus.</summary>
    private string VmIpFromPort(string bridgeIp, int port)
    {
        var lastDot = bridgeIp.LastIndexOf('.');
        return bridgeIp[..(lastDot + 1)] + (10 + port % 245);
    }

    /// <summary>The host paths the VM's daemon must resolve identically to the container
    /// binds: the configured absolute host roots, defaulting to the worker's own view when
    /// the explicit host path is unset (same directory when the worker runs on the host).</summary>
    private string WorkspaceHostRoot =>
        System.IO.Path.GetFullPath(
            _env.WorkspaceHostRoot.Length > 0 ? _env.WorkspaceHostRoot : _env.WorkspaceRoot);

    private string SecretsHostDir =>
        _env.SecretsHostDir.Length > 0 ? _env.SecretsHostDir : _env.SecretsDir;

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
            var port = devices is null ? null : VmDevices.ProxyPort(devices);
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

}

/// <summary>Worker-startup reaper (ADR-0010): destroys Incus VMs the run registry does not
/// know — leftovers of crashed provisioning between VM creation and the registry upsert.
/// Incus mode only; the direct posture has no VMs to reap.</summary>
public sealed class VmStartupReaper(IWorkflowVmManager vmManager) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => vmManager.ReapOrphansAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The idle VM sweeper (ticket #111): the VM-side analogue of the RunWatchdog —
/// a PeriodicTimer calling the manager's idle sweep. The RunWatchdog bounds a container's
/// life; nothing bounded a RUNNING registry-known VM's life — the sweep does, as a safety
/// net behind the event-driven settle-stops (ticket #98), never replacing them. Incus
/// mode only: the direct posture has no VMs. The per-tick catch keeps the loop alive
/// (the per-VM isolation lives inside the manager's sweep); a dead Postgres or a total
/// Incus outage degrades to skipped ticks, never a stopped service.</summary>
public sealed class VmIdleSweeper(
    IWorkflowVmManager vmManager,
    IOptionsMonitor<RunWorkerOptions> options,
    ILogger<VmIdleSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // the period is read once (a PeriodicTimer's cadence is fixed at start); the
        // threshold below re-reads at every sweep, so an edited settings file applies live
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.CurrentValue.IdleSweepSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await vmManager.SweepIdleVmsAsync(TimeSpan.FromMinutes(options.CurrentValue.IdleVmStopMinutes), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "idle VM sweep failed");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}

/// <summary>
/// The VM daemon's liveness probe (ticket #85): one `/_ping` attempt against the workflow
/// VM's daemon endpoint (the NAT proxy's listen). `false` — never a throw — means "not
/// yet": the manager polls it after the daemon-config restart, and exec surfaces no exit
/// code without a websocket, so the effect is the verification.
/// </summary>
public interface IVmDaemonProbe
{
    Task<bool> PingAsync(string bridgeIp, int port, CancellationToken ct);
}

/// <summary>The production probe: HTTP over plain TCP through the NAT proxy, one client per
/// endpoint (cached — the manager polls). Connect/read failures answer false, so a
/// connection timeout can never leak as a cancellation out of the provisioning flow.</summary>
public sealed class VmDaemonProbe(IOptions<DockerOptions> dockerOptions) : IVmDaemonProbe
{
    private readonly ConcurrentDictionary<string, HttpClient> _clients = [];

    public async Task<bool> PingAsync(string bridgeIp, int port, CancellationToken ct)
    {
        try
        {
            var client = _clients.GetOrAdd($"{bridgeIp}:{port}",
                _ => SocketHttpClient.CreateTcp(bridgeIp, port, dockerOptions.Value.SocketConnectTimeoutSeconds));
            using var response = await client.GetAsync("http://localhost/_ping", ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false; // the daemon is mid-restart or unreachable — keep polling
        }
    }
}
