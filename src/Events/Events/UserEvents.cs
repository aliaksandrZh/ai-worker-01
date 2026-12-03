namespace PiAgent.Events;

/// <summary>events.md "User events" — produced by user actions (or derived by the Poller).</summary>

/// <summary>
/// The Poller parsed a bot-mentioned command directive (grammar, author permission and
/// resolved target travel in the payload). Exactly three commands wake the worker:
/// start, stop, resume — the Orchestrator admits them (ADR-0007, GLOSSARY "Command").
/// </summary>
public sealed record UserCommand : RepositoryEvent
{
    public required long ItemNumber { get; init; }
    public required string Command { get; init; }
    public required long CommentId { get; init; }
    public required string Author { get; init; }
    public required string AuthorPermission { get; init; }
    public required string? Text { get; init; }

    public override string StreamKey => new ItemRef(Owner, Repo, ItemNumber).Key;
}
