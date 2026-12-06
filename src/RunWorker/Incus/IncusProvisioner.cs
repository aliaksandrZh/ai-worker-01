using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Platform.Http;

namespace PiAgent.RunWorker.Incus;

/// <summary>Incus configuration (ADR-0010: the daemon is a dev-machine dependency).</summary>
public sealed class IncusOptions
{
    public const string SectionName = "Incus";

    /// <summary>Incus REST API unix socket.</summary>
    public string SocketPath { get; set; } = "/var/lib/incus/unix.socket";

    /// <summary>The base VM image (Ubuntu with Docker preinstalled), version-pinned — built
    /// manually for now. Empty = incus mode is not usable (the readiness check fails closed).</summary>
    public string BaseImageFingerprint { get; set; } = "";

    /// <summary>First candidate host port for a VM's Docker-daemon proxy device; allocation
    /// scans upward until it finds one no registered VM claims and no host listener holds.</summary>
    public int DaemonPortBase { get; set; } = 23000;

    /// <summary>How many ports the allocation scans from DaemonPortBase.</summary>
    public int DaemonPortRange { get; set; } = 200;

    /// <summary>How long one VM's start may take (booting Ubuntu + Docker is the slow part).</summary>
    public int VmStartTimeoutSeconds { get; set; } = 120;

    /// <summary>How long the VM's Docker daemon may take to come back after the config restart's
    /// /_ping verification (the poll goes through the VM's NAT proxy — real liveness, not hope).</summary>
    public int DaemonRestartTimeoutSeconds { get; set; } = 30;

    /// <summary>The managed bridge network the VMs attach to — its host-side IPv4 is the
    /// NAT proxy's listen address, its subnet hosts the VMs' pinned static addresses.</summary>
    public string BridgeNetwork { get; set; } = "incusbr0";

    /// <summary>The host's local Docker registry port (ticket #85's image-delivery decision):
    /// `build-agents` pushes the profile images to `127.0.0.1:<port>` (path `library/<image>`,
    /// the shape a mirror pull of a Docker Hub image requests), and every VM's daemon.json
    /// mirror points at `http://<bridge-gateway>:<port>` — an insecure HTTP registry on the
    /// host side of the bridge, reachable from the VMs and their agent containers.</summary>
    public int RegistryPort { get; set; } = 5000;
}

/// <summary>Incus failure — transient: the caller retries. Failure semantics mirror the Docker
/// provisioning client: 404 = the VM is gone (idempotent paths), socket/daemon failures and
/// unexpected statuses throw — desired state is preserved and the caller retries.</summary>
public sealed class IncusProvisioningException(string message) : Exception(message);

/// <summary>Observed VM snapshot; `gone` when Incus reports no such instance.</summary>
public sealed record VmSnapshot(string State);

/// <summary>The VM parameters one Workflow needs (provisioning from Orchestrator-owned rows).</summary>
public sealed record VmPlan(string Name, string ImageFingerprint, IReadOnlyList<VmDevice> Devices);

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
/// create → start → stop → delete over the unix socket (same raw-HTTP posture as the Docker
/// provisioning client). The VM name keys on the Workflow GUID; the VM holds no authoritative
/// state (run tree, session and secrets are host mounts), so any drift is repaired by
/// re-provisioning. Library seam: no consumer wires it up yet.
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
    /// <summary>The managed network's configured IPv4 (`a.b.c.d/plen`), null when unset or
    /// the network does not exist; throws on outage.</summary>
    Task<string?> GetNetworkIpv4Async(string network, CancellationToken cancellationToken);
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
    /// <summary>Creates a directory in the VM (the files API's directory POST); existing is success.</summary>
    Task CreateDirectoryAsync(string vm, string path, CancellationToken cancellationToken);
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
    /// <summary>How long the daemon may take to finish one VM operation (create/start/stop/delete).
    /// The wait blocks on the daemon's own `/wait` endpoint, so this bounds the block, not the poll.</summary>
    private const int OperationWaitSeconds = 600;

    private readonly HttpClient _http;
    private readonly ILogger<IncusProvisioningClient> _logger;

    public IncusProvisioningClient(IOptions<IncusOptions> incusOptions, ILogger<IncusProvisioningClient> logger)
        : this(SocketHttpClient.Create(incusOptions.Value.SocketPath), logger) { }

    internal IncusProvisioningClient(HttpClient http, ILogger<IncusProvisioningClient> logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task CreateAsync(VmPlan plan, CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?>
        {
            ["name"] = plan.Name,
            ["type"] = "virtual-machine",
            ["source"] = new Dictionary<string, object?> { ["type"] = "image", ["fingerprint"] = plan.ImageFingerprint },
            ["devices"] = DeviceDefinitions(plan.Devices),
        };
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync("http://localhost/1.0/instances", content, cancellationToken);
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
        using var response = await _http.PatchAsync(
            $"http://localhost/1.0/instances/{Uri.EscapeDataString(vm)}", content, cancellationToken);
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
        using var wait = await _http.GetAsync($"http://localhost{operation}/wait?timeout={OperationWaitSeconds}", cancellationToken);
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
        using var response = await _http.DeleteAsync(
            $"http://localhost/1.0/instances/{Uri.EscapeDataString(vm)}", cancellationToken);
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
        using var response = await _http.PutAsync(
            $"http://localhost/1.0/instances/{Uri.EscapeDataString(vm)}/state", content, cancellationToken);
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
        using var response = await _http.GetAsync("http://localhost/1.0/instances?type=virtual-machine", cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus list answered {response.StatusCode:D}: {body}");
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Array)
            return metadata.EnumerateArray()
                .Select(entry => entry.GetString())
                .OfType<string>()
                .Where(url => url.Length > 0)
                .Select(url => Uri.UnescapeDataString(url.Split('/').Last()))
                .ToList();
        throw new IncusProvisioningException($"incus list answered an unexpected body: {body}");
    }

    public async Task<string?> GetNetworkIpv4Async(string network, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync($"http://localhost/1.0/networks/{Uri.EscapeDataString(network)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null; // no such network — the caller's not-ready path
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus network '{network}' answered {response.StatusCode:D}: {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("metadata", out var metadata)
               && metadata.TryGetProperty("config", out var config)
               && config.ValueKind == JsonValueKind.Object
               && config.TryGetProperty("ipv4.address", out var ipv4)
               && ipv4.ValueKind == JsonValueKind.String
            ? ipv4.GetString()
            : null;
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>?> GetInstanceDevicesAsync(
        string vm, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync($"http://localhost/1.0/instances/{Uri.EscapeDataString(vm)}", cancellationToken);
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

    public async Task PushFileAsync(string vm, string path, string content, CancellationToken cancellationToken)
    {
        using var file = new StringContent(content, Encoding.UTF8, "application/octet-stream");
        using var response = await _http.PostAsync(
            $"http://localhost/1.0/instances/{Uri.EscapeDataString(vm)}/files?path={Uri.EscapeDataString(path)}",
            file, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus file push '{vm}:{path}' answered {response.StatusCode:D}: {body}");
        await WaitOperationAsync(response, $"file push {path}", vm, body, cancellationToken);
    }

    public async Task<string?> ReadFileAsync(string vm, string path, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(
            $"http://localhost/1.0/instances/{Uri.EscapeDataString(vm)}/files?path={Uri.EscapeDataString(path)}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null; // absent — the ensure's compare treats it as drift
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus file read '{vm}:{path}' answered {response.StatusCode:D}: {body}");
        return body;
    }

    public async Task CreateDirectoryAsync(string vm, string path, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"http://localhost/1.0/instances/{Uri.EscapeDataString(vm)}/files?path={Uri.EscapeDataString(path)}")
        {
            Content = new ByteArrayContent([]),
        };
        request.Headers.TryAddWithoutValidation("X-Incus-type", "directory");
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus mkdir '{vm}:{path}' answered {response.StatusCode:D}: {body}");
        await WaitOperationAsync(response, $"mkdir {path}", vm, body, cancellationToken);
    }

    public async Task ExecAsync(string vm, IReadOnlyList<string> command, CancellationToken cancellationToken)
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
        using var response = await _http.PostAsync(
            $"http://localhost/1.0/instances/{Uri.EscapeDataString(vm)}/exec", content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new IncusProvisioningException($"incus exec '{vm}': VM not found");
        if (!response.IsSuccessStatusCode)
            throw new IncusProvisioningException($"incus exec '{vm}' answered {response.StatusCode:D}: {body}");
        // the operation's `return` field is unreliable without a websocket (always -1 —
        // observed): the caller verifies the command's effect, not its exit code
        await WaitOperationAsync(response, "exec", vm, body, cancellationToken);
    }

    public async Task<VmSnapshot> GetVmStateAsync(string vm, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync($"http://localhost/1.0/instances/{Uri.EscapeDataString(vm)}/state", cancellationToken);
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
