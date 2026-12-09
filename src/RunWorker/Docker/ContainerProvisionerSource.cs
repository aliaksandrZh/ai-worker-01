using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Platform.Http;
using PiAgent.RunWorker.Incus;

namespace PiAgent.RunWorker.Docker;

/// <summary>
/// The substrate seam (ADR-0010): the provisioner a Run's container operations address.
/// Direct mode → the host daemon client (unchanged behavior); incus mode → the workflow
/// VM's own daemon, behind its NAT proxy device at the registry-keyed endpoint. One Run's
/// provisioning, stop and watchdog paths all go through one resolution so create, inspect
/// and stop always speak to the same daemon the container lives on.
/// </summary>
public interface IContainerProvisionerSource
{
    /// <summary>The provisioner for the workflow's substrate. Incus mode resolves the
    /// endpoint from the run registry — call it only after the VM manager's
    /// EnsureRunningAsync has provisioned (and recorded) the workflow's VM.</summary>
    Task<IContainerProvisioner> ForWorkflowAsync(Guid workflowId, CancellationToken ct);
}

/// <summary>Direct mode: the host daemon client, the single pre-incus provisioner.</summary>
public sealed class DirectContainerProvisionerSource(IContainerProvisioner host) : IContainerProvisionerSource
{
    public Task<IContainerProvisioner> ForWorkflowAsync(Guid workflowId, CancellationToken ct) =>
        Task.FromResult(host);
}

/// <summary>
/// Incus mode: per-workflow provisioning clients against the workflow VM's daemon
/// (endpoint resolved from the run registry — one VM per Workflow, ADR-0010). The daemon
/// port is stable per workflow, so one client per workflow is cached; the container plan
/// and the Docker API contract are unchanged — only the endpoint differs.
/// </summary>
public sealed class IncusContainerProvisionerSource(
    IWorkflowVmManager vmManager,
    IOptions<DockerOptions> dockerOptions,
    ILoggerFactory loggerFactory) : IContainerProvisionerSource
{
    // the endpoint is resolved from the registry on every call (one cheap query): the key
    // carries the port, so a re-provisioned VM (new port) rebuilds its client instead of
    // serving a stale endpoint — and a destroyed workflow's VM can never be reused
    private readonly ConcurrentDictionary<string, IContainerProvisioner> _clients = [];

    public async Task<IContainerProvisioner> ForWorkflowAsync(Guid workflowId, CancellationToken ct)
    {
        var endpoint = await vmManager.GetEndpointAsync(workflowId, ct);
        return _clients.GetOrAdd($"{workflowId}:{endpoint.Port}", _ =>
            new DockerProvisioningClient(
                // the same Docker client class over a TCP-routed HttpClient: the URLs stay
                // `http://localhost/...` and the connect callback delivers to the VM's proxy
                SocketHttpClient.CreateTcp(endpoint.BridgeIp, endpoint.Port,
                    dockerOptions.Value.SocketConnectTimeoutSeconds),
                loggerFactory.CreateLogger<DockerProvisioningClient>()));
    }
}
