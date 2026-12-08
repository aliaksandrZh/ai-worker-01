using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Platform.Http;

namespace PiAgent.RunWorker.Docker;


/// <summary>Docker provisioning failure — the consumer turns it into a run_failed event (transient: the Orchestrator retries).</summary>
public sealed class DockerProvisioningException(string message) : Exception(message);

/// <summary>The container parameters one Run's agent container needs (provisioning from Orchestrator-owned rows).</summary>
public sealed record ContainerPlan(
    string Name,
    string Image,
    string[] Env,
    string[] Binds,
    IReadOnlyDictionary<string, string> Labels,
    decimal? Cpus,
    long? MemoryBytes,
    string Network);

/// <summary>Observed container snapshot (observed states are written back from observations);
/// exit facts come from `inspect`'s State block. FinishedAtUtc is null while the container has
/// never run (and for `removed`, where inspect has nothing to answer).</summary>
public sealed record ContainerSnapshot(string State, long? ExitCode, bool? OomKilled, DateTime? FinishedAtUtc = null);

/// <summary>
/// The minimal Docker Engine surface this system needs.
/// One container per Run: create → start → inspect → stop → remove over the unix socket.
/// Failure semantics: 404 = the container is gone (stop/remove
/// treat it as already-done, inspect reports `removed`); socket/daemon failures throw — desired state is
/// preserved and the caller retries.
/// </summary>
public interface IContainerProvisioner
{
    /// <summary>Creates the container; returns the Docker container id (null when creation failed).
    /// A name collision (409) force-removes the stale container and creates again — the name is
    /// `pi-session-{runId}` and provisioning is idempotent-guarded by the run-registry
    /// `run_container` row, so an existing container can only be a leftover from a crashed
    /// provisioning.</summary>
    Task<string?> CreateContainerAsync(ContainerPlan plan, CancellationToken cancellationToken);
    /// <summary>Starts the container then polls its state until `running`; false on exit/timeout.
    /// The poll cadence is the caller's (RunWorker:ContainerStatusPollIntervalSeconds).</summary>
    Task<bool> StartAndWaitRunningAsync(string container, TimeSpan timeout, TimeSpan pollInterval, CancellationToken cancellationToken);
    /// <summary>Observed container state; `removed` when Docker reports no such container; throws on outage.</summary>
    Task<ContainerSnapshot> GetContainerStateAsync(string container, CancellationToken cancellationToken);
    /// <summary>`docker stop`; true on stopped/already-stopped/already-gone, false when it cannot stop now.</summary>
    Task<bool> StopAsync(string container, CancellationToken cancellationToken);
    /// <summary>`docker rm` after the container has stopped; true on removed/already-gone.</summary>
    Task<bool> RemoveAsync(string container, CancellationToken cancellationToken);
    /// <summary>`docker image inspect`: true when the image reference exists locally, false when
    /// Docker answers 404 (no such image); throws on outage — the caller owns the failure path.</summary>
    Task<bool> ImageExistsAsync(string image, CancellationToken cancellationToken);
    /// <summary>Creates the agent network when absent (incus mode: the workflow's VM daemon
    /// starts with no networks — compose only shapes the host daemon). A name collision (409)
    /// is success — the network exists. Throws on outage.</summary>
    Task EnsureNetworkAsync(string network, CancellationToken cancellationToken);
}

public sealed class DockerProvisioningClient : IContainerProvisioner
{
    private readonly HttpClient _http;
    private readonly ILogger<DockerProvisioningClient> _logger;

    public DockerProvisioningClient(IOptions<DockerOptions> dockerOptions, ILogger<DockerProvisioningClient> logger)
        : this(SocketHttpClient.Create(dockerOptions), logger) { }

    internal DockerProvisioningClient(HttpClient http, ILogger<DockerProvisioningClient> logger)
    {
        _http = http;
        _logger = logger;
    }

    /// <summary>Creates the container; returns the Docker container id (null when creation failed).
    /// A name collision (409) force-removes the stale container and creates again — the name is
    /// `pi-session-{runId}` and provisioning is idempotent-guarded by the run-registry
    /// `run_container` row, so an existing container can only be a leftover from a crashed
    /// provisioning. A 404 "No such image"
    /// pulls the image through this daemon (the Engine API never pulls at container create —
    /// observed against a VM daemon whose mirror was configured and serving) and retries the
    /// create once — ticket #85's delivery decision: the mirror serves the profile image, the
    /// provisioner issues the pull.</summary>
    public async Task<string?> CreateContainerAsync(ContainerPlan plan, CancellationToken cancellationToken)
    {
        var created = await CreateCoreAsync(plan, cancellationToken);
        if (created is not null)
            return created;
        _logger.LogWarning("docker create '{name}' collided — force-removing the stale container", plan.Name);
        await RemoveCoreAsync(plan.Name, force: true, cancellationToken);
        return await CreateCoreAsync(plan, cancellationToken);
    }

    private async Task<string?> CreateCoreAsync(ContainerPlan plan, CancellationToken cancellationToken)
    {
        var hostConfig = new Dictionary<string, object?>
        {
            ["Binds"] = plan.Binds,
            ["Init"] = true, // the Komodo-era extra_args `--init`
            ["NetworkMode"] = plan.Network,
            ["RestartPolicy"] = new Dictionary<string, object?> { ["Name"] = "no" },
        };
        if (plan.Cpus is { } cpus)
            hostConfig["NanoCpus"] = (long)(cpus * 1_000_000_000m);
        if (plan.MemoryBytes is { } memory)
            hostConfig["Memory"] = memory;
        var payload = new Dictionary<string, object?>
        {
            ["Image"] = plan.Image,
            ["Env"] = plan.Env,
            ["Labels"] = plan.Labels,
            ["HostConfig"] = hostConfig,
            ["NetworkingConfig"] = new Dictionary<string, object?>
            {
                ["EndpointsConfig"] = new Dictionary<string, object?> { [plan.Network] = new Dictionary<string, object?>() },
            },
        };
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(
            $"http://localhost/containers/create?name={Uri.EscapeDataString(plan.Name)}", content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
            return null; // the caller's collision policy
        if (response.StatusCode == HttpStatusCode.NotFound && body.Contains("No such image", StringComparison.Ordinal))
        {
            // the Engine API does not pull at create (observed against the VM daemon): a missing
            // profile image is pulled explicitly — the mirror serves it — then the create retries once
            _logger.LogInformation("docker create '{name}': image {image} missing — pulling through this daemon", plan.Name, plan.Image);
            await PullImageAsync(plan.Image, cancellationToken);
            using var retry = await _http.PostAsync(
                $"http://localhost/containers/create?name={Uri.EscapeDataString(plan.Name)}", content, cancellationToken);
            var retryBody = await retry.Content.ReadAsStringAsync(cancellationToken);
            if (!retry.IsSuccessStatusCode)
                throw new DockerProvisioningException($"docker create '{plan.Name}' answered {retry.StatusCode:D}: {retryBody}");
            using var retryDocument = JsonDocument.Parse(retryBody);
            return retryDocument.RootElement.TryGetProperty("Id", out var retryId) && retryId.ValueKind == JsonValueKind.String
                ? retryId.GetString()
                : null;
        }
        if (!response.IsSuccessStatusCode)
            throw new DockerProvisioningException($"docker create '{plan.Name}' answered {response.StatusCode:D}: {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("Id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;
    }

    /// <summary>`docker pull` over the Engine API (`POST /images/create?fromImage=&tag=`). The
    /// response is a progress-line stream whose terminal `error` entry is the pull's failure —
    /// it must be read to completion either way, so the pull's effect is observed, not assumed.</summary>
    private async Task PullImageAsync(string image, CancellationToken cancellationToken)
    {
        // the reference's trailing `:tag` splits into the query pair; a bare name pulls :latest
        var separator = image.LastIndexOf(':');
        var (fromImage, tag) = separator > image.LastIndexOf('/')
            ? (image[..separator], image[(separator + 1)..])
            : (image, "latest");
        using var response = await _http.PostAsync(
            $"http://localhost/images/create?fromImage={Uri.EscapeDataString(fromImage)}&tag={Uri.EscapeDataString(tag)}",
            content: null, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new DockerProvisioningException($"docker pull '{image}' answered {response.StatusCode:D}: {body}");
        foreach (var line in body.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            using var entry = JsonDocument.Parse(line);
            if (entry.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                throw new DockerProvisioningException($"docker pull '{image}' failed: {error.GetString()}");
        }
    }

    public async Task<bool> ImageExistsAsync(string image, CancellationToken cancellationToken)
    {
        // a valid image reference ([a-zA-Z0-9._:/-]) is path-safe: the tag's colon and the
        // registry path's slashes travel verbatim, matching `docker image inspect {image}`
        using var response = await _http.GetAsync($"http://localhost/images/{image}/json", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false; // no such image — the caller's quiet early exit
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new DockerProvisioningException($"docker image inspect '{image}' answered {response.StatusCode:D}: {body}");
        return true;
    }

    public async Task EnsureNetworkAsync(string network, CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?> { ["Name"] = network };
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync("http://localhost/networks/create", content, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Conflict)
            return; // already exists — idempotent
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new DockerProvisioningException($"docker network create '{network}' answered {response.StatusCode:D}: {body}");
    }

    public async Task<bool> StartAndWaitRunningAsync(string container, TimeSpan timeout, TimeSpan pollInterval, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsync($"http://localhost/containers/{container}/start", content: null, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new DockerProvisioningException($"docker start '{container}': container not found");
        if (response.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.NotModified))
            throw new DockerProvisioningException($"docker start '{container}' answered {response.StatusCode:D}: {body}");

        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var snapshot = await GetContainerStateAsync(container, cancellationToken);
            switch (snapshot.State)
            {
                case "running":
                    return true;
                case "exited" or "dead":
                    _logger.LogWarning("docker container {container} exited/dead while waiting for start", container);
                    return false;
            }
            await Task.Delay(pollInterval, cancellationToken);
        }
        _logger.LogWarning("docker container {container} did not reach running within {timeout}", container, timeout);
        return false;
    }

    public async Task<ContainerSnapshot> GetContainerStateAsync(string container, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync($"http://localhost/containers/{container}/json", cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return new ContainerSnapshot("removed", null, null);
        if (!response.IsSuccessStatusCode)
            throw new DockerProvisioningException($"docker inspect '{container}' answered {response.StatusCode:D}: {body}");
        using var document = JsonDocument.Parse(body);
        var state = document.RootElement.GetProperty("State");
        var name = state.TryGetProperty("Status", out var status) && status.ValueKind == JsonValueKind.String
            ? status.GetString()!
            : "unknown";
        long? exitCode = state.TryGetProperty("ExitCode", out var exit) && exit.ValueKind == JsonValueKind.Number
            ? exit.GetInt64()
            : null;
        bool? oom = null;
        if (state.TryGetProperty("OOMKilled", out var oomKilled) && oomKilled.ValueKind is JsonValueKind.True or JsonValueKind.False)
            oom = oomKilled.GetBoolean();
        // docker stamps FinishedAt with the zero time while the container never ran
        DateTime? finishedAt = null;
        if (state.TryGetProperty("FinishedAt", out var finished) && finished.ValueKind == JsonValueKind.String
            && DateTime.TryParse(finished.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            && parsed > DateTime.UnixEpoch)
            finishedAt = parsed;
        return new ContainerSnapshot(name, exitCode, oom, finishedAt);
    }

    public async Task<bool> StopAsync(string container, CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsync($"http://localhost/containers/{container}/stop", content: null, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotModified or HttpStatusCode.NotFound)
            return true; // stopped / already stopped / already gone — idempotent
        if (response.StatusCode == HttpStatusCode.Conflict)
            return false; // paused or restarting — cannot stop now, the caller retries
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new DockerProvisioningException($"docker stop '{container}' answered {response.StatusCode:D}: {body}");
    }

    public Task<bool> RemoveAsync(string container, CancellationToken cancellationToken) =>
        RemoveCoreAsync(container, force: false, cancellationToken);

    private async Task<bool> RemoveCoreAsync(string container, bool force, CancellationToken cancellationToken)
    {
        using var response = await _http.DeleteAsync(
            $"http://localhost/containers/{Uri.EscapeDataString(container)}{(force ? "?force=true" : string.Empty)}", cancellationToken);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound)
            return true; // removed / already gone — idempotent
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new DockerProvisioningException($"docker rm '{container}' answered {response.StatusCode:D}: {body}");
    }
}
