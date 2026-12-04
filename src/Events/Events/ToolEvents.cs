namespace PiAgent.Events;

/// <summary>events.md "Agent tool events" — every communication tool call produces exactly one event
/// (the trimmed worker-loop set, T3).</summary>

/// <summary>submit_specs → the implementation spec is published as an issue comment.</summary>
public sealed record SpecsSubmitted : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required string Specs { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>request_clarification → waiting_for_human; the @bot /resume reply starts the next Run.
/// CommentUrl (T1 expand phase, optional) points at the comment the agent posted itself
/// before calling — recorded, no consumer yet.</summary>
public sealed record ClarificationRequested : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required string Question { get; init; }
    public required string? Context { get; init; }
    public string? CommentUrl { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>report_blocker → waiting_for_human.</summary>
public sealed record BlockerReported : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required string Description { get; init; }
    public required string Cause { get; init; }
    public required IReadOnlyList<string> Options { get; init; }
    public string? CommentUrl { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>request_decision → waiting_for_human.</summary>
public sealed record ReviewDecisionRequested : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required string Issue { get; init; }
    public required string Context { get; init; }
    public required IReadOnlyList<string> Options { get; init; }
    public string? CommentUrl { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>report_env_issue → waiting_for_human until the environment is restored.</summary>
public sealed record EnvIssueReported : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required string Description { get; init; }
    public required string WhatIsNeeded { get; init; }
    public string? CommentUrl { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>
/// report_progress → the Orchestrator sets the Status label from the fixed vocabulary and
/// publishes the note (when present) as a short comment (GLOSSARY "Progress report").
/// </summary>
public sealed record ProgressReported : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required string Status { get; init; }
    public required string? Note { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>
/// submit_pr_description → the worker's PR title/body carrier (publication rule: the
/// Orchestrator creates the PR after run_completed — a PR cannot exist before its head
/// branch, so the number is known only for later updates).
/// </summary>
public sealed record PrDescriptionSubmitted : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required long? PrNumber { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}

/// <summary>
/// report_pr_creation → the worker reports a Pull Request it created itself (the
/// direct-publication signal, docs name `pr_reported`): the Orchestrator validates the URL
/// structurally against the workflow's repository and records the PR number as the
/// Workflow's head PR (the pointer the Review wake consumes, fed by PrPublished today).
/// No status, delivery or publication change — the old submit_pr_description path keeps
/// publishing the PR after run completion (T1 expand phase).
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

/// <summary>submit_specs args (docs/flows tools.md signature).</summary>
public sealed record SpecsPayload
{
    public required string Specs { get; init; }
}

/// <summary>request_clarification args (the question form; commentUrl = the comment the
/// agent posted itself before calling, optional).</summary>
public sealed record ClarificationPayload
{
    public required string Question { get; init; }
    public string? Context { get; init; }
    public string? CommentUrl { get; init; }
}

/// <summary>report_blocker args (what happened + causes + options).</summary>
public sealed record BlockerPayload
{
    public required string Description { get; init; }
    public required string Cause { get; init; }
    public required IReadOnlyList<string> Options { get; init; }
    public string? CommentUrl { get; init; }
}

/// <summary>request_decision args (issue + context + options).</summary>
public sealed record DecisionPayload
{
    public required string Issue { get; init; }
    public required string Context { get; init; }
    public required IReadOnlyList<string> Options { get; init; }
    public string? CommentUrl { get; init; }
}

/// <summary>report_env_issue args.</summary>
public sealed record EnvIssuePayload
{
    public required string Description { get; init; }
    public required string WhatIsNeeded { get; init; }
    public string? CommentUrl { get; init; }
}

/// <summary>submit_pr_description args.</summary>
public sealed record PrDescription
{
    public required string Title { get; init; }
    public required string Body { get; init; }
}

/// <summary>report_pr_creation args — the URL of the PR the agent created itself.</summary>
public sealed record PrCreationPayload
{
    public required string PrUrl { get; init; }
}

/// <summary>report_progress args (status from the fixed label vocabulary, optional note).</summary>
public sealed record ProgressPayload
{
    public required string Status { get; init; }
    public string? Note { get; init; }
}
