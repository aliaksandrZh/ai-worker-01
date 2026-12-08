using PiAgent.Events;

namespace PiAgent.Orchestration.State;

/// <summary>
/// The Workflow → Run hierarchy (ADR-0007): the Workflow IS the GitHub Issue's work —
/// it carries the lifecycle status and owns its Runs directly. There is no Task entity
/// and no stage routing: the worker decides every next step itself.
/// </summary>
public sealed record WorkflowRow(
    /// <summary>The Workflow GUID (ADR-0010): the Orchestrator generates it at workflow
    /// creation — the Workflow's primary identity, shared by every run and event.</summary>
    Guid Id,
    string Owner,
    string Repo,
    long ItemNumber,
    string Status,
    string? AgentBranch,
    string? HeadSha,
    long? HeadPrNumber)
{
    public ItemRef Item => new(Owner, Repo, ItemNumber);
}

public sealed record RunRow(long Id, Guid WorkflowId, string Status, RunInput Input);

/// <summary>
/// Workflow statuses (docs/flows events.md): working (a Run is active),
/// waiting_for_human (paused for exactly one user reply), delivered (the reported PR
/// recorded), cancelled, closed (Issue closed).
/// </summary>
public static class WorkflowStatuses
{
    public const string Working = "working";
    public const string WaitingForHuman = "waiting_for_human";
    public const string Delivered = "delivered";
    public const string Cancelled = "cancelled";
    public const string Closed = "closed";
}

public static class RunStatuses
{
    public const string Scheduled = "scheduled";
    public const string Processing = "processing";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

/// <summary>Run states that occupy the Workflow's single active slot.</summary>
public static class ActiveRunStatuses
{
    public static readonly string[] Values = [RunStatuses.Scheduled, RunStatuses.Processing];
}
