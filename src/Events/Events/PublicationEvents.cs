namespace PiAgent.Events;

/// <summary>events.md "Publication events (Orchestrator → Publisher)".</summary>

/// <summary>A notification comment on the issue (rejections, escalations, progress notes).</summary>
public sealed record PublishComment : RepositoryEvent
{
    public required long EntityNumber { get; init; }
    public required string IdempotencyKey { get; init; }
    public required string Body { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, EntityNumber).Key;
}

/// <summary>PR creation after an implement Run; PR update on further rounds.</summary>
public sealed record PublishPr : RepositoryEvent
{
    public required PublishPrKind Kind { get; init; }
    public required long ItemNumber { get; init; }
    public required string IdempotencyKey { get; init; }
    public required string HeadBranch { get; init; }
    public required string BaseBranch { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public required long? PrNumber { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, PrNumber ?? 0).Key;
}

/// <summary>
/// Publisher, after a successful PR create/update: the real PR number GitHub assigned
/// (docs/incident-2026-11-26-review-item27.md, Case B — reviews targeted the issue number).
/// The Orchestrator records it as the Workflow's head_pr_number so review runs post to
/// the actual pull request.
/// </summary>
public sealed record PrPublished : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required long PrNumber { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>
/// A Status label write (GLOSSARY "Status label"): adding a fixed-vocabulary label or
/// removing one (the awaiting-user overlay on resume, stale status labels on a switch).
/// The write rides the same key-once guard as comments/PRs (docs/publisher.md).
/// </summary>
public sealed record PublishLabel : RepositoryEvent
{
    public required long EntityNumber { get; init; }
    public required string IdempotencyKey { get; init; }
    public required string Label { get; init; }
    public required bool Remove { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, EntityNumber).Key;
}

public enum PublishPrKind
{
    Create,
    Update,
}

/// <summary>
/// A PR publication died permanently (the Publisher announces it before dead-lettering):
/// the Orchestrator parks the Workflow waiting on that PR — processing must never be a
/// terminal state. Appended for PublishPr only: the one publication the delivery waits
/// on; comment failures are best-effort and leave nothing stranded.
/// </summary>
public sealed record PublishFailed : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required string IdempotencyKey { get; init; }
    public required string Cause { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

