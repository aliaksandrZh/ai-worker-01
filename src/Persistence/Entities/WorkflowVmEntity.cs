namespace PiAgent.Persistence.Entities;

/// <summary>
/// The workflow's Incus VM as the run registry knows it (ADR-0010): one row per Workflow,
/// keyed by the Workflow GUID — the VM's name and its host daemon port. Written when the
/// VM is (re)provisioned, deleted when the Workflow's VM is destroyed; the worker's
/// startup reaping compares Incus's existing VMs against these rows.
/// </summary>
public sealed class WorkflowVmEntity
{
    public Guid WorkflowId { get; set; }
    public required string VmName { get; set; }
    public int DaemonPort { get; set; }
    public DateTime CreatedAt { get; set; }
}
