namespace PiAgent.Events;

/// <summary>events.md "Agent tool events" — every communication tool call produces exactly one event
/// (the seven-signal set, T4 — the agent's own gh comment is the user-visible content; the
/// signals carry no payload prose).</summary>

/// <summary>request_clarification → waiting_for_human; the @bot /resume reply starts the next Run.
/// CommentUrl (optional) points at the comment the agent posted itself before calling —
/// recorded, no consumer yet.</summary>
public sealed record ClarificationRequested : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public string? CommentUrl { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>report_blocker → waiting_for_human.</summary>
public sealed record BlockerReported : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public string? CommentUrl { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>request_decision → waiting_for_human.</summary>
public sealed record ReviewDecisionRequested : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public string? CommentUrl { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>report_env_issue → waiting_for_human until the environment is restored.</summary>
public sealed record EnvIssueReported : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public string? CommentUrl { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>
/// report_progress → the Orchestrator sets the Status label from the fixed vocabulary
/// (GLOSSARY "Progress report"); the label is the whole visible contract — notes are
/// ordinary comments the agent posts itself (T4).
/// </summary>
public sealed record ProgressReported : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required string Status { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>
/// report_pr_creation → the worker reports a Pull Request it created itself (the
/// direct-publication signal, docs name `pr_reported`): the Orchestrator validates the URL
/// structurally against the workflow's repository and records the PR number as the
/// Workflow's head PR — the pointer the Review wake and review-revision pinning consume.
/// Delivery itself keys on the Run's report: a run completion with a reported PR flips the
/// Workflow `delivered` (T3 — the Publisher no longer creates PRs).
/// </summary>
public sealed record PrCreationReported : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required string PrUrl { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

// ---- payload records (ticket 01 wire contract) ---------------------------------------------
// What the agent sends as the call's args — no Owner/Repo/ItemNumber envelope; the Run
// Worker's tool-event adapter (docs/run-worker.md route tool) adds the envelope from the
// Run context and appends the typed event to the root item's stream. Required members
// make a form that does not match the contract shape deterministic garbage at the seatbelt.

/// <summary>The escalation markers' args: the URL of the comment the agent posted itself
/// before calling (optional — the comment is the user-visible content; the marker only
/// parks).</summary>
public sealed record EscalationPayload
{
    public string? CommentUrl { get; init; }
}

/// <summary>report_pr_creation args — the URL of the PR the agent created itself.</summary>
public sealed record PrCreationPayload
{
    public required string PrUrl { get; init; }
}

/// <summary>report_progress args (status from the fixed label vocabulary).</summary>
public sealed record ProgressPayload
{
    public required string Status { get; init; }
}
