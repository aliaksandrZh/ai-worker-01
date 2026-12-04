namespace PiAgent.Persistence.Entities;

/// <summary>
/// A registered repository (GLOSSARY, ADR-0010): runtime-managed state, not config
/// plane — the sync's polling working set and the PR-base branch source, managed
/// through the AppHost's /ui Blazor pages.
/// </summary>
public sealed class RepositoryEntity
{
    public long Id { get; set; }
    public required string Owner { get; set; }
    public required string Name { get; set; }
    public string? DefaultBranch { get; set; }
    public bool Enabled { get; set; }
    public DateTime CreatedAt { get; set; }
}
