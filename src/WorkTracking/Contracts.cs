namespace PiAgent.WorkTracking;

/// <summary>
/// Provider-neutral references. Provider-native IDs are opaque and scoped by provider/project;
/// a display number such as "#42" is never a globally unique identity.
/// </summary>
public sealed record WorkItemReference(
    string Provider,
    string Project,
    string Id,
    string Kind,
    string? DisplayId = null,
    string? Url = null);

public sealed record ChangeRequestReference(
    string Provider,
    string Project,
    string Id,
    string? DisplayId = null,
    string? Url = null);

public sealed record ProjectBoardReference(
    string Provider,
    string Project,
    string Id,
    string? Url = null);

public enum WorkItemState
{
    Open,
    Closed
}

public enum ChangeRequestState
{
    Open,
    Closed,
    Merged
}

public enum ChangeRequestReviewState
{
    Pending,
    Approved,
    ChangesRequested,
    Commented,
    Dismissed
}

public enum WorkItemRelationshipKind
{
    ParentOf,
    ChildOf,
    Blocks,
    BlockedBy,
    RelatesTo
}

public sealed record WorkItemSnapshot(
    WorkItemReference Reference,
    string Title,
    string Body,
    WorkItemState State,
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> Assignees,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record WorkItemComment(
    string Id,
    string Author,
    string Body,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ChangeRequestSnapshot(
    ChangeRequestReference Reference,
    WorkItemReference? LinkedWorkItem,
    string Title,
    string Body,
    ChangeRequestState State,
    string SourceBranch,
    string TargetBranch,
    string? HeadCommit,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ChangeRequestReview(
    string Id,
    string Author,
    ChangeRequestReviewState State,
    string Body,
    DateTimeOffset SubmittedAt);

public sealed record WorkItemQuery(
    string? Search = null,
    WorkItemState? State = null,
    IReadOnlyList<string>? Labels = null,
    int Page = 1,
    int PageSize = 50);

public sealed record CreateWorkItem(
    string Title,
    string Body,
    IReadOnlyList<string>? Labels = null);

public sealed record UpdateWorkItem(
    string? Title = null,
    string? Body = null);

public sealed record WorkItemRelationship(
    WorkItemReference Source,
    WorkItemReference Target,
    WorkItemRelationshipKind Kind);

public sealed record ProjectBoardColumn(
    string Key,
    string Name);

public sealed record ProjectBoardItemSnapshot(
    WorkItemReference WorkItem,
    string? ColumnKey,
    string? ColumnName);

public sealed record WorkTrackerCapabilities(
    bool SupportsLabels,
    bool SupportsParentChildRelationships,
    bool SupportsBlockingDependencies,
    bool SupportsChangeRequests);

public sealed record ProjectBoardCapabilities(
    bool SupportsItemListing,
    bool SupportsItemMoves);

/// <summary>
/// Read-side Work Tracker contract. Implementations normalize provider responses and keep
/// pagination, native IDs, rate limits, and API details behind this interface.
/// </summary>
public interface IWorkTrackerReader
{
    string Provider { get; }
    WorkTrackerCapabilities Capabilities { get; }

    Task<WorkItemSnapshot?> GetWorkItemAsync(
        WorkItemReference reference,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkItemSnapshot>> ListWorkItemsAsync(
        string project,
        WorkItemQuery query,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkItemComment>> ListCommentsAsync(
        WorkItemReference reference,
        CancellationToken cancellationToken);

    Task<ChangeRequestSnapshot?> GetChangeRequestAsync(
        ChangeRequestReference reference,
        CancellationToken cancellationToken);

    Task<string> GetChangeRequestDiffAsync(
        ChangeRequestReference reference,
        string? path,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ChangeRequestReview>> ListChangeRequestReviewsAsync(
        ChangeRequestReference reference,
        CancellationToken cancellationToken);
}

/// <summary>
/// Write-side Work Tracker contract. Calls are made by control-plane components (Publisher),
/// never directly by agent containers.
/// </summary>
public interface IWorkTrackerWriter
{
    string Provider { get; }
    WorkTrackerCapabilities Capabilities { get; }

    Task<WorkItemReference> CreateWorkItemAsync(
        string project,
        CreateWorkItem request,
        CancellationToken cancellationToken);

    Task UpdateWorkItemAsync(
        WorkItemReference reference,
        UpdateWorkItem request,
        CancellationToken cancellationToken);

    Task AddCommentAsync(
        WorkItemReference reference,
        string body,
        CancellationToken cancellationToken);

    Task SetLabelsAsync(
        WorkItemReference reference,
        IReadOnlyList<string> labels,
        CancellationToken cancellationToken);

    Task SetStateAsync(
        WorkItemReference reference,
        WorkItemState state,
        CancellationToken cancellationToken);

    Task SetRelationshipAsync(
        WorkItemRelationship relationship,
        CancellationToken cancellationToken);

    Task<ChangeRequestReference> CreateOrUpdateChangeRequestAsync(
        WorkItemReference workItem,
        string title,
        string body,
        string sourceBranch,
        string targetBranch,
        ChangeRequestReference? existing,
        CancellationToken cancellationToken);

    Task SubmitReviewAsync(
        ChangeRequestReference reference,
        ChangeRequestReviewState state,
        string body,
        CancellationToken cancellationToken);
}

/// <summary>
/// Read-side Project Board contract. Column keys are logical configuration values; adapters
/// resolve them to provider-native fields/options/labels.
/// </summary>
public interface IProjectBoardReader
{
    string Provider { get; }
    ProjectBoardCapabilities Capabilities { get; }

    Task<IReadOnlyList<ProjectBoardColumn>> ListColumnsAsync(
        ProjectBoardReference board,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ProjectBoardItemSnapshot>> ListItemsAsync(
        ProjectBoardReference board,
        CancellationToken cancellationToken);
}

/// <summary>
/// Write-side Project Board contract. The target column is a logical key, never a provider
/// field/option/label ID.
/// </summary>
public interface IProjectBoardWriter
{
    string Provider { get; }
    ProjectBoardCapabilities Capabilities { get; }

    Task MoveItemAsync(
        ProjectBoardReference board,
        WorkItemReference workItem,
        string targetColumnKey,
        CancellationToken cancellationToken);
}
