namespace PiAgent.Events;

/// <summary>events.md "Publication events (Orchestrator → Publisher)".</summary>

/// <summary>A system notification comment on the issue (rejections, run failures with exhausted
/// retries, incomplete-delivery parks) — the Orchestrator-authored content the Publisher still
/// publishes; the agent's own content (comments, the PR) travels no more (T3/T4: the agent
/// authors it via gh; escalations park, they do not relay).</summary>
public sealed record PublishComment : RepositoryEvent
{
    public required long EntityNumber { get; init; }
    public required string IdempotencyKey { get; init; }
    public required string Body { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, EntityNumber).Key;
}

/// <summary>
/// A Status label write (GLOSSARY "Status label"): adding a fixed-vocabulary label or
/// removing one (the awaiting-user overlay on resume, stale status labels on a switch).
/// The write rides the same key-once guard as comments (docs/publisher.md).
/// </summary>
public sealed record PublishLabel : RepositoryEvent
{
    public required long EntityNumber { get; init; }
    public required string IdempotencyKey { get; init; }
    public required string Label { get; init; }
    public required bool Remove { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, EntityNumber).Key;
}


