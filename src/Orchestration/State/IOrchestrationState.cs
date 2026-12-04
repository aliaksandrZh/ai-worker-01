using PiAgent.Events;

namespace PiAgent.Orchestration.State;

/// <summary>
/// One orchestration transaction: orchestration state changes and the events that
/// announce them commit atomically (docs/eventlog.md invariant 6). Created via
/// IOrchestrationState.BeginAsync.
/// </summary>
public interface IOrchestrationUnitOfWork : IAsyncDisposable
{
    IEventTransaction Events { get; }
}

public interface IOrchestrationUnitOfWorkFactory
{
    /// <summary>
    /// Begins one event reaction: state changes and appended events commit atomically.
    /// The causation event id (the claimed log row being processed) stamps every event
    /// appended in the unit of work that carries none of its own (docs/event-correlation.md).
    /// </summary>
    Task<IOrchestrationUnitOfWork> BeginAsync(long? causationEventId, CancellationToken ct);
}

/// <summary>
/// Orchestration state (Workflow/Run rows). Every operation participates in the
/// unit of work passed to it — the atomicity unit is one event reaction.
/// </summary>
public interface IOrchestrationState
{
    IOrchestrationUnitOfWorkFactory Factory { get; }

    /// <summary>Existing Workflow for the item, without creating one.</summary>
    Task<WorkflowRow?> FindWorkflowAsync(ItemRef item, IOrchestrationUnitOfWork uow, CancellationToken ct);

    /// <summary>
    /// The Workflow whose head PR is the given pull request — the linked-PR resolution
    /// for PR-stream events (review_added wakes, pr_updated pins): a PR carries the
    /// PR's number, while the Workflow row is keyed by its Issue.
    /// </summary>
    Task<WorkflowRow?> FindWorkflowByPrNumberAsync(string owner, string repo, long prNumber, IOrchestrationUnitOfWork uow, CancellationToken ct);

    Task<WorkflowRow> GetOrCreateWorkflowAsync(ItemRef item, IOrchestrationUnitOfWork uow, CancellationToken ct);

    Task<WorkflowRow> GetWorkflowAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct);

    Task SetWorkflowStatusAsync(long workflowId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct);

    /// <summary>
    /// Records the Workflow's run-input pointers: the agent branch a resumed Run continues
    /// (from the completed Run's git facts) and the head commit a review-feedback Run pins
    /// (from the same facts or from pr_updated). Non-null values overwrite; null preserves.
    /// </summary>
    Task SetWorkflowPointersAsync(long workflowId, string? agentBranch, string? headSha, IOrchestrationUnitOfWork uow, CancellationToken ct);

    /// <summary>
    /// Records the Workflow's head PR number — fed by the agent's pr_reported report
    /// (the direct-publication signal, T3). Resumed runs and review feedback post to it.
    /// </summary>
    Task SetWorkflowHeadPrNumberAsync(long workflowId, long prNumber, IOrchestrationUnitOfWork uow, CancellationToken ct);

    Task<long> CreateRunAsync(long workflowId, RunInput input, IOrchestrationUnitOfWork uow, CancellationToken ct);

    Task<RunRow> GetRunAsync(long runId, IOrchestrationUnitOfWork uow, CancellationToken ct);

    /// <summary>The Workflow's run still in flight (the one-active-run rule) — null when idle.</summary>
    Task<RunRow?> GetActiveRunAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct);

    /// <summary>The Workflow's most recent run of any status (session-continuation resumes) — null before the first run.</summary>
    Task<RunRow?> GetLatestRunAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct);

    Task SetRunStatusAsync(long runId, string status, IOrchestrationUnitOfWork uow, CancellationToken ct);

    /// <summary>All runs of the Workflow, oldest first (retry accounting, the stop path).</summary>
    Task<IReadOnlyList<RunRow>> ListRunsAsync(long workflowId, IOrchestrationUnitOfWork uow, CancellationToken ct);

    /// <summary>
    /// The registered repository's default_branch (ADR-0010) — the PR base a Run points
    /// at, resolved inside the scheduling unit of work (same transaction). Null when no
    /// registered row (or a blank branch): the Orchestrator applies its fallback.
    /// Case-insensitive on owner/name, like the registration check.
    /// </summary>
    Task<string?> FindDefaultBranchAsync(string owner, string repo, IOrchestrationUnitOfWork uow, CancellationToken ct);
}
