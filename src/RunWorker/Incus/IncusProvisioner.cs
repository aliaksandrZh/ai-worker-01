using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Platform.Config;
using PiAgent.Platform.Http;

namespace PiAgent.RunWorker.Incus;

/// <summary>
/// The Incus Settings group (ADR-0011, ticket #120): the provisioning knobs and the
/// transport's values (endpoint, certificate, fingerprints, project, bridge IP, registry
/// port) — all of them settings-file keys, the same group as every other setting (no
/// separate machine plane; env keeps the override channel while compose still forwards
/// it). No defaults: a missing or invalid key is an explicit error naming the key.
/// Incus-mode consumers read the group at startup (the readiness gate, the VM manager),
/// so validation fails host startup; direct mode never reads the group. (ADR-0010: the
/// daemon is a dev-machine dependency; ticket #92: the transport is a restricted TLS
/// client, project-scoped.)
/// </summary>
public sealed class IncusOptions
{
    public const string SectionName = "Incus";

    // --- the transport's values (the secrets-side identities and the machine's addresses) ---

    /// <summary>The daemon's HTTPS listener (its `core.https_address`): the unix socket is
    /// retired from the incus mode's contract (ticket #92) — the restricted TLS client
    /// speaks HTTPS only. Required key; the initializer only satisfies nullability.</summary>
    public string Endpoint { get; set; } = "";

    /// <summary>The client certificate's PEM bundle (CERTIFICATE + PRIVATE KEY blocks), a
    /// host-managed secret file like the GitHub PAT files — delivered through the secrets
    /// mount, never baked, never an environment value. Trusted by Incus restricted to
    /// <see cref="Project"/>. Empty → incus mode is not usable (readiness fails closed).
    /// Required key; the initializer only satisfies nullability.</summary>
    public string CertificateFile { get; set; } = "";

    /// <summary>The Incus project every Run Worker provisioned VM lives in (the trust-store
    /// certificate is restricted to it; the transport scopes every request to it).
    /// Required key; the initializer only satisfies nullability.</summary>
    public string Project { get; set; } = "";

    /// <summary>The host-side IPv4 of <see cref="BridgeNetwork"/> (compose's INCUS_BRIDGE_IP):
    /// the NAT-proxy listen address, the daemon endpoint's host and the callback base's host.
    /// Read from configuration, not from the daemon — a restricted certificate sees a
    /// redacted network config (empty config map, observed on Incus 6.0.7). Empty → incus
    /// mode fails closed at provisioning. Required key; the initializer only satisfies
    /// nullability.</summary>
    public string BridgeIp { get; set; } = "";

    /// <summary>Optional SHA-256 pin of the daemon's (self-signed) server certificate, hex,
    /// either case. Empty = accept it as-is: the endpoint is host-loopback and the trust
    /// anchor is the client certificate itself. Required key (compose wires the empty
    /// default); the initializer only satisfies nullability.</summary>
    public string ServerFingerprint { get; set; } = "";

    /// <summary>The base VM image (Ubuntu with Docker preinstalled), version-pinned — built
    /// manually for now. Empty = incus mode is not usable (the readiness check fails closed).
    /// Required key; the initializer only satisfies nullability.</summary>
    public string BaseImageFingerprint { get; set; } = "";

    // --- the provisioning knobs (ADR-0011) ---

    /// <summary>The provisioned VM's CPU limit (`limits.cpu`, ticket #100): an unbounded VM
    /// (the default profile carries no `limits.*`) froze under a heavy build inside it —
    /// twice, reproducibly. The committed file carries the baseline value; every dev
    /// machine edits it there.</summary>
    public int VmCpu { get; set; }

    /// <summary>The VM capacity limit (ticket #106, ADR-0010 amendment): how many Active VMs
    /// (Running or still starting) may exist at once. A `run_scheduled` claimed beyond the
    /// ceiling is deferred — re-claimed every poll until a slot frees — never failed.
    /// `0` = unlimited. Direct mode has no VMs and is never limited.</summary>
    public int MaxActiveVms { get; set; }

    /// <summary>The provisioned VM's memory limit (`limits.memory`, ticket #100). The
    /// committed file carries the baseline value; every dev machine edits it there.
    /// Required key; the initializer only satisfies nullability.</summary>
    public string VmMemory { get; set; } = "";

    /// <summary>First candidate host port for a VM's Docker-daemon proxy device; allocation
    /// scans upward until it finds one no registered VM claims and no host listener holds.</summary>
    public int DaemonPortBase { get; set; }

    /// <summary>How many ports the allocation scans from DaemonPortBase.</summary>
    public int DaemonPortRange { get; set; }

    /// <summary>How long one VM's start may take (booting Ubuntu + Docker is the slow part).</summary>
    public int VmStartTimeoutSeconds { get; set; }

    /// <summary>How long the VM's Docker daemon may take to come back after the config restart's
    /// /_ping verification (the poll goes through the VM's NAT proxy — real liveness, not hope).</summary>
    public int DaemonRestartTimeoutSeconds { get; set; }

    /// <summary>How long the VM's Incus agent may take to boot after the start beat reports
    /// Running — the files/exec plane polls the same call until it answers (the agent boot
    /// is part of "started", observed on Incus 6.0.7).</summary>
    public int VmAgentBootTimeoutSeconds { get; set; }

    /// <summary>The host's local Docker registry port (ticket #85's image-delivery decision):
    /// `build-agents` pushes the profile images to `127.0.0.1:<port>` (path `library/<image>`,
    /// the shape a mirror pull of a Docker Hub image requests), and every VM's daemon.json
    /// mirror points at `http://<bridge-gateway>:<port>` — an insecure HTTP registry on the
    /// host side of the bridge, reachable from the VMs and their agent containers. Required
    /// key; the initializer only satisfies nullability.</summary>
    public int RegistryPort { get; set; }

    /// <summary>The docker systemd drop-in's FILE NAME the VM's TCP-listener configuration
    /// lives in, under `/etc/systemd/system/docker.service.d` — the path half of the
    /// drift-repair baseline (the content half is `DaemonDropIn`). The base image bakes the
    /// same name: the build script reads this settings-file key, so image and worker can
    /// never disagree on the path (the mismatch would fire the drift repair on every fresh
    /// VM). A single path segment ending in `.conf` — systemd ignores non-`.conf` drop-ins.
    /// Required key; the initializer only satisfies nullability.</summary>
    public string DaemonDropInName { get; set; } = "";

    /// <summary>The VM-internal root of the per-Run workspace directories (incus mode): the
    /// agent's workspace clone lives on the VM's own ext4, NOT on the host run-tree share —
    /// that share is virtiofs, whose transport does not support mmap (`MAP_SHARED` →
    /// `ENODEV`), and MSBuild's assembly resolution memory-maps DLLs, so `dotnet
    /// build/test` on a bind sourced from the share fails (ticket #86, OBS-11). The
    /// container's /workspace binds from here; only the VM's daemon resolves it, so the
    /// path never needs to exist on the host. Required key; the initializer only satisfies
    /// nullability.</summary>
    public string WorkspaceRoot { get; set; } = "";

    /// <summary>The managed bridge network the VMs attach to (ticket #132): the nic
    /// device's parent. The Incus deployment scripts read the same key, so the image,
    /// the worker and the scripts can never disagree on the network.</summary>
    public string BridgeNetwork { get; set; } = "";

    /// <summary>The Docker TCP listener port INSIDE each VM (ticket #132): the daemon
    /// drop-in's `-H` and the NAT proxy's connect target — one value across the runtime
    /// and the base-image install/build scripts (the build script renders the same key
    /// into the baked drop-in).</summary>
    public int DockerDaemonPort { get; set; }

    /// <summary>The base VM image's alias (`azh-run-base`): the build script re-points it
    /// at the new fingerprint and Bootstrap/`.env` checks resolve to it (readiness checks
    /// the fingerprint, never the alias).</summary>
    public string BaseImageAlias { get; set; } = "";

    /// <summary>The throwaway VM the base image is built in (`azh-img-build`).</summary>
    public string BaseImageBuildVm { get; set; } = "";

    /// <summary>How long the daemon may take to finish one VM operation (create/start/
    /// stop/delete). The wait blocks on the daemon's own `/wait` endpoint, so this bounds
    /// the block, not the poll.</summary>
    public int OperationWaitSeconds { get; set; }

    /// <summary>The TLS transport's connect ceiling (seconds): a dev-machine daemon on
    /// host-loopback connects in milliseconds; anything longer is an outage.</summary>
    public int ConnectTimeoutSeconds { get; set; }

    /// <summary>One readiness check's ceiling (seconds; connect is bounded separately by
    /// the TLS transport).</summary>
    public int ReadinessTimeoutSeconds { get; set; }

    /// <summary>The polling interval while waiting for the VM's Incus agent to boot (seconds).</summary>
    public int AgentBootPollIntervalSeconds { get; set; }

    /// <summary>The polling interval while waiting for the VM Docker daemon to answer
    /// after its config restart (seconds).</summary>
    public int DaemonPollIntervalSeconds { get; set; }

    /// <summary>The group's startup validation: every provisioning knob must carry a usable
    /// value — a missing key is already rejected by the binding (ADR-0011); an explicit but
    /// unusable one fails here, naming the key. The machine-plane values are not validated
    /// here: their empties are the designed fail-closed postures (the readiness gate and
    /// the transport refuse to start naming the key).</summary>
    public static void Validate(IncusOptions options)
    {
        if (options.VmCpu <= 0)
            throw new ConfigException("configuration error: Incus:VmCpu must be a positive integer");
        if (string.IsNullOrWhiteSpace(options.VmMemory))
            throw new ConfigException("configuration error: Incus:VmMemory must be a non-empty memory limit");
        if (options.MaxActiveVms < 0)
            throw new ConfigException("configuration error: Incus:MaxActiveVms must be zero or a positive integer");
        if (options.DaemonPortBase <= 0)
            throw new ConfigException("configuration error: Incus:DaemonPortBase must be a positive integer");
        if (options.DaemonPortRange <= 0)
            throw new ConfigException("configuration error: Incus:DaemonPortRange must be a positive integer");
        if (options.VmStartTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: Incus:VmStartTimeoutSeconds must be a positive integer");
        if (options.DaemonRestartTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: Incus:DaemonRestartTimeoutSeconds must be a positive integer");
        if (options.VmAgentBootTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: Incus:VmAgentBootTimeoutSeconds must be a positive integer");
        if (string.IsNullOrWhiteSpace(options.WorkspaceRoot))
            throw new ConfigException("configuration error: Incus:WorkspaceRoot must be a non-empty VM-internal path");
        if (string.IsNullOrWhiteSpace(options.BridgeNetwork))
            throw new ConfigException("configuration error: Incus:BridgeNetwork must be a non-empty network name");
        if (options.DockerDaemonPort <= 0)
            throw new ConfigException("configuration error: Incus:DockerDaemonPort must be a positive integer");
        if (string.IsNullOrWhiteSpace(options.BaseImageAlias))
            throw new ConfigException("configuration error: Incus:BaseImageAlias must be a non-empty image alias");
        if (string.IsNullOrWhiteSpace(options.BaseImageBuildVm))
            throw new ConfigException("configuration error: Incus:BaseImageBuildVm must be a non-empty VM name");
        if (options.OperationWaitSeconds <= 0)
            throw new ConfigException("configuration error: Incus:OperationWaitSeconds must be a positive integer");
        if (options.ConnectTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: Incus:ConnectTimeoutSeconds must be a positive integer");
        if (options.ReadinessTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: Incus:ReadinessTimeoutSeconds must be a positive integer");
        if (options.AgentBootPollIntervalSeconds <= 0)
            throw new ConfigException("configuration error: Incus:AgentBootPollIntervalSeconds must be a positive integer");
        if (options.DaemonPollIntervalSeconds <= 0)
            throw new ConfigException("configuration error: Incus:DaemonPollIntervalSeconds must be a positive integer");
        if (string.IsNullOrWhiteSpace(options.DaemonDropInName)
            || options.DaemonDropInName.Contains('/')
            || !options.DaemonDropInName.EndsWith(".conf", StringComparison.Ordinal))
            throw new ConfigException(
                "configuration error: Incus:DaemonDropInName must be a single path segment ending in .conf "
                + "(the systemd drop-in the VM's TCP-listener config lives in — systemd ignores non-.conf drop-ins)");
    }
}

/// <summary>Incus failure — transient: the caller retries. Failure semantics mirror the Docker
/// provisioning client: 404 = the VM is gone (idempotent paths), transport/daemon failures and
/// unexpected statuses throw — desired state is preserved and the caller retries.</summary>
public sealed class IncusProvisioningException(string message) : Exception(message);

/// <summary>Observed VM snapshot; `gone` when Incus reports no such instance.</summary>
public sealed record VmSnapshot(string State);

/// <summary>The VM parameters one Workflow needs (provisioning from Orchestrator-owned rows).</summary>
public sealed record VmPlan(
    string Name,
    string ImageFingerprint,
    IReadOnlyList<VmDevice> Devices,
    /// <summary>The instance-level config the create payload carries (the VM's resource
    /// limits among others — ticket #100). Null = no config; an existing VM is never
    /// re-configured by the provisioner, so a manual `incus config set` wins until the VM
    /// is destroyed and re-created from the plan.</summary>
    IReadOnlyDictionary<string, string>? Config = null);

/// <summary>An Incus device attached to a VM's definition.</summary>
public abstract record VmDevice(string Name);

/// <summary>A proxy device publishing a VM-side TCP endpoint on a host address (NAT mode:
/// the listen is a host interface address — the bridge IP, never 127.0.0.1 — and the
/// connect target must be one of the instance's static IPv4 addresses).</summary>
public sealed record VmProxyDevice(string Name, string ListenAddress, string ConnectAddress) : VmDevice(Name);

/// <summary>A disk device mounting a host directory at an in-VM path (host run tree, secrets).</summary>
public sealed record VmDiskDevice(string Name, string HostPath, string VmPath) : VmDevice(Name);

/// <summary>A nic pinning the VM's static IPv4 on the managed bridge — the NAT proxy's
/// connect target (Incus requires the connect IP to be one of the instance's static IPv4
/// addresses) and the anchor that keeps the VM's daemon endpoint stable across boots.</summary>
public sealed record VmNicDevice(string Name, string Parent, string Ipv4Address) : VmDevice(Name);

/// <summary>
/// The minimal Incus REST API surface this system needs: one VM per Workflow (ADR-0010) —
/// create → start → stop → delete over the restricted TLS transport (ticket #92; the same
/// raw-HTTP posture as the Docker provisioning client). The VM name keys on the Workflow
/// GUID; the VM holds no authoritative state (run tree, session and secrets are host
/// mounts), so any drift is repaired by re-provisioning.
/// </summary>
public interface IVmProvisioner
{
    /// <summary>Creates the VM with its devices; a name collision (the Workflow-GUID-keyed
    /// name already exists — Incus answers 409 or, on some paths, a 500 whose error says
    /// "already exists"; observed against the real daemon) is success — the VM holds no
    /// authoritative state, so the existing one is reused and any drift is repaired by
    /// re-provisioning, never by destroying its Docker cache.</summary>
    Task CreateAsync(VmPlan plan, CancellationToken cancellationToken);
    /// <summary>Starts the VM then polls its state until `Running`; false on boot failure/timeout.
    /// Already-running is success; gone or outage throws — the caller owns the failure path.</summary>
    Task<bool> StartAndWaitRunningAsync(string vm, TimeSpan timeout, CancellationToken cancellationToken);
    /// <summary>`incus stop`; true on stopped/already-stopped/already-gone — idempotent. An outage
    /// or a stop that leaves the VM running throws — the caller retries.</summary>
    Task<bool> StopAsync(string vm, CancellationToken cancellationToken);
    /// <summary>`incus delete`; true on deleted/already-gone — idempotent.</summary>
    Task<bool> DeleteAsync(string vm, CancellationToken cancellationToken);
    /// <summary>Attaches one device (proxy or disk) to an existing VM's definition (PATCH;
    /// a same-name attach replaces a drifted device). Device removal is deferred — the VM
    /// holds no authoritative state, so repairs re-provision instead of detaching.
    /// Gone or outage throws — the caller owns the failure path.</summary>
    Task AttachDeviceAsync(string vm, VmDevice device, CancellationToken cancellationToken);
    /// <summary>Observed VM state; `gone` when Incus reports no such instance; throws on outage.</summary>
    Task<VmSnapshot> GetVmStateAsync(string vm, CancellationToken cancellationToken);
    /// <summary>Names of every virtual machine Incus currently holds — the Incus side of the
    /// worker's startup orphan reap (ADR-0010: existing VMs compared against the registry).</summary>
    Task<IReadOnlyList<string>> ListVmsAsync(CancellationToken cancellationToken);
    /// <summary>An instance's device definitions (device name → its properties), null when
    /// the instance is gone; throws on outage. The allocation reads existing VMs' proxy
    /// devices so a crashed (registry-less) VM's port is still claimed — its pinned VM
    /// address derives from the port, so an unclaimed port would double-book an IP.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>?> GetInstanceDevicesAsync(
        string vm, CancellationToken cancellationToken);

    /// <summary>`incus file push`: writes a text file into the VM (parent must exist —
    /// CreateDirectoryAsync); the VM holds no authoritative state, so the provisioning flow
    /// reads the file back (ReadFileAsync) and pushes only on drift.</summary>
    Task PushFileAsync(string vm, string path, string content, CancellationToken cancellationToken);
    /// <summary>`incus file pull`: the file's text content, null when absent (404); throws on outage.
    /// The daemon-config ensure compares this against the desired content to stay idempotent.</summary>
    Task<string?> ReadFileAsync(string vm, string path, CancellationToken cancellationToken);
    /// <summary>Creates a directory in the VM (the files API's directory POST); existing is success.
    /// uid/gid/mode are carried by the POST's X-Incus headers — the workspace ensure creates
    /// the Run's directory owned by the container user from birth, so no exec/chown (whose
    /// exit code the daemon does not report) is ever needed.</summary>
    Task CreateDirectoryAsync(string vm, string path, int? uid, int? gid, string? mode, CancellationToken cancellationToken);
    /// <summary>Runs one command inside the VM (the exec API, non-interactive, no websocket) and
    /// waits for the operation. The daemon reports no exit code without a websocket (metadata
    /// `return` is always -1 — observed), so the caller verifies the command's EFFECT (e.g.
    /// polling the daemon endpoint after the docker restart) instead of its exit status.</summary>
    Task ExecAsync(string vm, IReadOnlyList<string> command, CancellationToken cancellationToken);
}

/// <summary>Reads the device shapes the provisioning client produces — beside the shapes
/// themselves, so a device-definition change updates its readers.</summary>
public static class VmDevices
{
    /// <summary>An existing VM's daemon-proxy port, parsed from its devices block; null when
    /// the proxy device is absent or malformed.</summary>
    public static int? ProxyPort(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> devices)
    {
        if (!devices.TryGetValue("docker-daemon", out var proxy)
            || !proxy.TryGetValue("listen", out var listen))
            return null;
        // listen is `tcp:<bridge>:<port>`; the trailing segment is the port
        var segments = listen.Split(':');
        return segments.Length is 3 && int.TryParse(segments[2], out var port) ? port : null;
    }
}

public sealed class IncusProvisioningClient : IVmProvisioner
{
    private readonly ILogger<IncusProvisioningClient> _logger;

    public IncusProvisioningClient(IOptions<IncusOptions> incusOptions, ILogger<IncusProvisioningClient> logger)
        : this(
            incusOptions.Value.OperationWaitSeconds,
            TimeSpan.FromSeconds(incusOptions.Value.AgentBootPollIntervalSeconds),
            new Lazy<HttpClient>(() => IncusTlsClient.Create(incusOptions.Value)),
            TimeSpan.FromSeconds(incusOptions.Value.VmAgentBootTimeoutSeconds),
            logger) { }

    /// <summary>The tests' constructor: the same surface over a caller-provided HTTP client
    /// (the fake daemon), with the operation wait and the agent-boot poll stated explicitly.</summary>
    internal IncusProvisioningClient(
        HttpClient http, int agentBootTimeoutMs, int operationWaitSeconds, int agentBootPollIntervalMs,
        ILogger<IncusProvisioningClient> logger)
        : this(operationWaitSeconds, TimeSpan.FromMilliseconds(agentBootPollIntervalMs),
            new Lazy<HttpClient>(() => http), TimeSpan.FromMilliseconds(agentBootTimeoutMs), logger) { }

    private IncusProvisioningClient(
        int operationWaitSeconds, TimeSpan agentBootPollInterval, Lazy<HttpClient> http,
        TimeSpan agentBootTimeout, ILogger<IncusProvisioningClient> logger)
    {
        _operationWaitSeconds = operationWaitSeconds;
        _agentBootPollInterval = agentBootPollInterval;
        _http = http;
        AgentBootTimeout = agentBootTimeout;
        _logger = logger;
    }

    /// <summary>How long the daemon may take to finish one VM operation (create/start/stop/delete,
    /// Incus:OperationWaitSeconds). The wait blocks on the daemon's own `/wait` endpoint, so
    /// this bounds the block, not the poll.</summary>
    private readonly int _operationWaitSeconds;

    /// <summary>The polling interval while waiting for the VM's Incus agent to boot
    /// (Incus:AgentBootPollIntervalSeconds).</summary>
    private readonly TimeSpan _agentBootPollInterval;

    /// <summary>The transport is built on first use: a missing certificate file is a
    /// misconfiguration the readiness check names, not a constructor-time crash of the
    /// host; once built it serves every call.</summary>
    private readonly Lazy<HttpClient> _http;

    private HttpClient Http => _http.Value;

    /// <summary>Every request is relative and rides the transport's project scoping
    /// (IncusTlsClient); the daemon's operation URLs carry no project param (observed —
    /// only the resources list echoes it), so the scoped handler adds it exactly once.</summary>

    public async Task CreateAsync(VmPlan plan, CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["name"] = plan.Name,
            ["type"] = "virtual-machine",
            ["source"] = new Dictionary<string, object?> { ["type"] = "image", ["fingerprint"] = plan.ImageFingerprint },
            ["config"] = plan.Config ?? new Dictionary<string, string>(),
            ["devices"] = DeviceDefinitions(plan.Devices),
        };
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await Http.PostAsync("/1.0/instances", content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict || AlreadyExists(response, body))
            return; // already created — idempotent (see IVmProvisioner.CreateAsync)
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus create '{plan.Name}' answered {response.StatusCode:D}: {body}");
        await WaitOperationAsync(response, "create", plan.Name, body, cancellationToken);
    }

    public async Task AttachDeviceAsync(string vm, VmDevice device, CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?> { ["devices"] = DeviceDefinitions([device]) };
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await Http.PatchAsync(
            $"/1.0/instances/{Uri.EscapeDataString(vm)}", content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new IncusProvisioningException($"incus device attach '{vm}': VM not found");
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus device attach '{vm}' answered {response.StatusCode:D}: {body}");
        await WaitOperationAsync(response, "device attach", vm, body, cancellationToken);
    }

    /// <summary>The daemon's own wording for a create that raced an existing instance —
    /// Incus does not consistently use 409 for it (observed: 500 with "already exists").</summary>
    private static bool AlreadyExists(HttpResponseMessage response, string body) =>
        (int)response.StatusCode >= 500 && body.Contains("already exists", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Incus `devices` block for a set of VM devices (proxy, nic and disk shapes).
    /// Proxies are always NAT mode: Incus supports only NAT proxies on VM instances, and a NAT
    /// proxy forwards only traffic that arrives through an interface (never host-loopback
    /// originated), so the listen address is the host's bridge IP, not 127.0.0.1.</summary>
    private static Dictionary<string, IReadOnlyDictionary<string, string>> DeviceDefinitions(IEnumerable<VmDevice> devices) =>
        devices.ToDictionary(
            device => device.Name,
            device => device switch
            {
                VmProxyDevice proxy => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>
                {
                    ["type"] = "proxy",
                    ["listen"] = proxy.ListenAddress,
                    ["connect"] = proxy.ConnectAddress,
                    ["nat"] = "true",
                },
                VmNicDevice nic => new Dictionary<string, string>
                {
                    ["type"] = "nic",
                    ["nictype"] = "bridged",
                    ["parent"] = nic.Parent,
                    ["ipv4.address"] = nic.Ipv4Address,
                },
                VmDiskDevice disk => new Dictionary<string, string>
                {
                    ["type"] = "disk",
                    ["source"] = disk.HostPath,
                    ["path"] = disk.VmPath,
                },
                _ => throw new IncusProvisioningException($"unknown VM device '{device.Name}'"),
            });

    /// <summary>202 responses carry an async operation URL; the operation's final state decides
    /// success (a 200/sync response is already final and passes through).</summary>
    private async Task WaitOperationAsync(HttpResponseMessage response, string what, string vm, string body, CancellationToken cancellationToken)
    {
        if (response.StatusCode != HttpStatusCode.Accepted)
            return; // sync success
        using var accepted = JsonDocument.Parse(body);
        var operation = accepted.RootElement.TryGetProperty("operation", out var url) && url.ValueKind == JsonValueKind.String
            ? url.GetString()!
            : response.Headers.Location?.ToString()
                ?? throw new IncusProvisioningException($"incus {what} '{vm}' answered 202 without an operation");
        using var wait = await Http.GetAsync($"{operation}/wait?timeout={_operationWaitSeconds}", cancellationToken);
        var waitBody = await wait.Content.ReadAsStringAsync(cancellationToken);
        if (!wait.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus {what} '{vm}' wait answered {wait.StatusCode:D}: {waitBody}");
        using var document = JsonDocument.Parse(waitBody);
        var metadata = document.RootElement.GetProperty("metadata");
        var status = metadata.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        var err = metadata.TryGetProperty("err", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        if (status != "Success")
            throw new IncusProvisioningException($"incus {what} '{vm}' operation ended {status ?? "unknown"}: {err}");
    }

    public async Task<bool> StartAndWaitRunningAsync(string vm, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var snapshot = await GetVmStateAsync(vm, cancellationToken);
        if (snapshot.State == "Running")
            return true; // already running — idempotent
        if (snapshot.State == "gone")
            throw new IncusProvisioningException($"incus start '{vm}': VM not found");
        await ChangeStateAsync(vm, "start", after => after.State == "Running", cancellationToken);

        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            snapshot = await GetVmStateAsync(vm, cancellationToken);
            switch (snapshot.State)
            {
                case "Running":
                    return true;
                case "Stopped" or "Error":
                    _logger.LogWarning("incus VM {vm} is {state} while waiting for start", vm, snapshot.State);
                    return false;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
        _logger.LogWarning("incus VM {vm} did not reach Running within {timeout}", vm, timeout);
        return false;
    }

    public async Task<bool> StopAsync(string vm, CancellationToken cancellationToken)
    {
        var snapshot = await GetVmStateAsync(vm, cancellationToken);
        if (snapshot.State is "Stopped" or "gone")
            return true; // already stopped / already gone — idempotent
        await ChangeStateAsync(vm, "stop", after => after.State is "Stopped" or "gone", cancellationToken);
        return true;
    }

    public async Task<bool> DeleteAsync(string vm, CancellationToken cancellationToken)
    {
        using var response = await Http.DeleteAsync(
            $"/1.0/instances/{Uri.EscapeDataString(vm)}", cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return true; // already gone — idempotent
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus delete '{vm}' answered {response.StatusCode:D}: {body}");
        await WaitOperationAsync(response, "delete", vm, body, cancellationToken);
        return true;
    }

    /// <summary>PUTs `action` to the VM's state and waits for the operation; `settled` decides
    /// whether a refused PUT or a failed operation is a concurrent caller's win (idempotent)
    /// or a real failure. Gone is never settled here — the caller's check decides first.</summary>
    private async Task ChangeStateAsync(string vm, string action, Func<VmSnapshot, bool> settled, CancellationToken cancellationToken)
    {
        using var content = new StringContent(
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["action"] = action }), Encoding.UTF8, "application/json");
        using var response = await Http.PutAsync(
            $"/1.0/instances/{Uri.EscapeDataString(vm)}/state", content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var raced = await GetVmStateAsync(vm, cancellationToken); // a concurrent action may have won between our check and the PUT
            if (settled(raced))
                return;
            throw new IncusProvisioningException($"incus {action} '{vm}' answered {response.StatusCode:D}: {body}");
        }
        try
        {
            await WaitOperationAsync(response, action, vm, body, cancellationToken);
        }
        catch (IncusProvisioningException)
        {
            var raced = await GetVmStateAsync(vm, cancellationToken); // the operation failed; a concurrent action may still have settled it
            if (settled(raced))
                return;
            throw;
        }
    }

    public async Task<IReadOnlyList<string>> ListVmsAsync(CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync("/1.0/instances?type=virtual-machine", cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus list answered {response.StatusCode:D}: {body}");
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Array)
            return metadata.EnumerateArray()
                .Select(entry => entry.GetString())
                .OfType<string>()
                .Where(url => url.Length > 0)
                .Select(InstanceNameFromUrl)
                .ToList();
        throw new IncusProvisioningException($"incus list answered an unexpected body: {body}");
    }

    /// <summary>An instance URL's bare name — the scoped transport makes the daemon answer
    /// with project-carrying URLs (`/1.0/instances/&lt;name&gt;?project=azh`), and the name
    /// must stay a name: the orphan reap and the port allocation parse the Workflow GUID
    /// out of it.</summary>
    internal static string InstanceNameFromUrl(string url) =>
        Uri.UnescapeDataString(url.Split('?')[0].Split('/').Last());

    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>?> GetInstanceDevicesAsync(
        string vm, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync($"/1.0/instances/{Uri.EscapeDataString(vm)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus instance '{vm}' answered {response.StatusCode:D}: {body}");
        using var document = JsonDocument.Parse(body);
        var devices = new Dictionary<string, IReadOnlyDictionary<string, string>>();
        if (document.RootElement.TryGetProperty("metadata", out var metadata)
            && metadata.TryGetProperty("devices", out var block)
            && block.ValueKind == JsonValueKind.Object)
            foreach (var device in block.EnumerateObject())
            {
                var properties = new Dictionary<string, string>();
                if (device.Value.ValueKind == JsonValueKind.Object)
                    foreach (var property in device.Value.EnumerateObject())
                        if (property.Value.ValueKind == JsonValueKind.String)
                            properties[property.Name] = property.Value.GetString()!;
                devices[device.Name] = properties;
            }
        return devices;
    }

    public Task PushFileAsync(string vm, string path, string content, CancellationToken cancellationToken) =>
        WaitForVmAgentAsync(vm, cancellationToken, async () =>
        {
            using var file = new StringContent(content, Encoding.UTF8, "application/octet-stream");
            using var response = await Http.PostAsync(
                $"/1.0/instances/{Uri.EscapeDataString(vm)}/files?path={Uri.EscapeDataString(path)}",
                file, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new IncusProvisioningException($"incus file push '{vm}:{path}' answered {response.StatusCode:D}: {body}");
            await WaitOperationAsync(response, $"file push {path}", vm, body, cancellationToken);
        });

    public Task<string?> ReadFileAsync(string vm, string path, CancellationToken cancellationToken) =>
        WaitForVmAgentAsync(vm, cancellationToken, async () =>
        {
            using var response = await Http.GetAsync(
                $"/1.0/instances/{Uri.EscapeDataString(vm)}/files?path={Uri.EscapeDataString(path)}", cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return (string?)null; // absent — the ensure's compare treats it as drift
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new IncusProvisioningException($"incus file read '{vm}:{path}' answered {response.StatusCode:D}: {body}");
            return body;
        });

    public Task CreateDirectoryAsync(string vm, string path, int? uid, int? gid, string? mode, CancellationToken cancellationToken) =>
        WaitForVmAgentAsync(vm, cancellationToken, async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"/1.0/instances/{Uri.EscapeDataString(vm)}/files?path={Uri.EscapeDataString(path)}")
            {
                Content = new ByteArrayContent([]),
            };
            request.Headers.TryAddWithoutValidation("X-Incus-type", "directory");
            if (uid is { } u)
                request.Headers.TryAddWithoutValidation("X-Incus-uid", u.ToString());
            if (gid is { } g)
                request.Headers.TryAddWithoutValidation("X-Incus-gid", g.ToString());
            if (mode is { } m)
                request.Headers.TryAddWithoutValidation("X-Incus-mode", m);
            using var response = await Http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new IncusProvisioningException($"incus mkdir '{vm}:{path}' answered {response.StatusCode:D}: {body}");
            await WaitOperationAsync(response, $"mkdir {path}", vm, body, cancellationToken);
        });

    public Task ExecAsync(string vm, IReadOnlyList<string> command, CancellationToken cancellationToken) =>
        WaitForVmAgentAsync(vm, cancellationToken, async () =>
        {
            var payload = new Dictionary<string, object?>
            {
                ["command"] = command,
                ["environment"] = new Dictionary<string, string>(),
                ["wait-for-websocket"] = false,
                ["interactive"] = false,
                ["user"] = 0,
                ["group"] = 0,
            };
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await Http.PostAsync(
                $"/1.0/instances/{Uri.EscapeDataString(vm)}/exec", content, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new IncusProvisioningException($"incus exec '{vm}': VM not found");
            if (!response.IsSuccessStatusCode)
                throw new IncusProvisioningException($"incus exec '{vm}' answered {response.StatusCode:D}: {body}");
            // the operation's `return` field is unreliable without a websocket (always -1 —
            // observed): the caller verifies the command's effect, not its exit code
            await WaitOperationAsync(response, "exec", vm, body, cancellationToken);
        });

    /// <summary>The VM agent's boot is part of "started": the files/exec plane answers 500
    /// "VM agent isn't currently running" right after the start beat reports Running
    /// (observed against the real daemon). The daemon-config ensure must wait it out — a
    /// bounded poll of the same call, not a caller-visible failure that wedges a Run on a
    /// boot the VM is already performing.</summary>
    internal readonly TimeSpan AgentBootTimeout;

    private Task WaitForVmAgentAsync(string vm, CancellationToken cancellationToken, Func<Task> operation) =>
        WaitForVmAgentAsync(vm, cancellationToken, async () => { await operation(); return true; });

    private async Task<T> WaitForVmAgentAsync<T>(string vm, CancellationToken cancellationToken, Func<Task<T>> operation)
    {
        var deadline = DateTime.UtcNow + AgentBootTimeout;
        while (true)
        {
            try
            {
                return await operation();
            }
            catch (IncusProvisioningException exception) when (
                exception.Message.Contains("VM agent isn't currently running", StringComparison.Ordinal)
                && DateTime.UtcNow < deadline)
            {
                _logger.LogDebug("incus VM {vm}: the agent is still booting — retrying ({message})", vm, exception.Message);
                await Task.Delay(_agentBootPollInterval, cancellationToken);
            }
        }
    }

    public async Task<VmSnapshot> GetVmStateAsync(string vm, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync($"/1.0/instances/{Uri.EscapeDataString(vm)}/state", cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new VmSnapshot("gone");
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus state '{vm}' answered {response.StatusCode:D}: {body}");
        using var document = JsonDocument.Parse(body);
        var metadata = document.RootElement.GetProperty("metadata");
        return new VmSnapshot(
            metadata.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
                ? status.GetString()!
                : "unknown");
    }
}
