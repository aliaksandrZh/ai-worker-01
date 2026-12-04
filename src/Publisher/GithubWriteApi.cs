using PiAgent.Events;

namespace PiAgent.Publisher;

/// <summary>
/// The GitHub write adapter seam (docs/publisher.md): one implementation in production
/// (REST), a fake in tests — two adapters justify the seam. Every method is one atomic
/// mutation; comments and Status labels are the only writes left (T3: the agent creates
/// its PR itself, the Publisher never touches PRs).
/// </summary>
public interface IGithubWriteApi
{
    /// <summary>Posts a comment on an issue or PR; returns the comment id.</summary>
    Task<long> CreateCommentAsync(PublishComment evt, CancellationToken ct);

    /// <summary>Adds or removes one Status label on the issue; returns no artifact id.</summary>
    Task<long> SetLabelAsync(PublishLabel evt, CancellationToken ct);
}

/// <summary>
/// Error classification (docs/publisher.md): retryable failures throw
/// <see cref="GithubTransientException"/> (EventLog redelivers); permanent ones throw
/// <see cref="GithubPermanentException"/> (the consumer poisons straight to dead-letter).
/// </summary>
public sealed class GithubTransientException(string message, int? retryAfterSeconds = null)
    : Exception(message)
{
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

public sealed class GithubPermanentException(string message) : Exception(message);
