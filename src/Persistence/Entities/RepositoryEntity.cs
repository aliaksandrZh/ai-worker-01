namespace PiAgent.Persistence.Entities;

/// <summary>
/// One registered repository (ADR-0011): the repository registry's row — the registry is
/// the only configuration that lives in Postgres. Owner/name is the GitHub identity the
/// sync polls and the Orchestrator resolves; Enabled gates the sync; Allowlist and
/// DefaultBranch are the repository's Registry settings (GLOSSARY "Repository settings").
/// </summary>
public sealed class RepositoryEntity
{
    public string Owner { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>Disabled rows are not registered for the sync's polling set.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The comment author allowlist; NULL = not set (the registry seeds it with the
    /// repository owner when a value is written), [] explicitly empties it, disabling
    /// list filtering (the write-permission baseline remains).
    /// </summary>
    public string[]? Allowlist { get; set; }

    /// <summary>The PR base branch a RunInput points at; NULL falls back to the Orchestrator's default.</summary>
    public string? DefaultBranch { get; set; }
}
