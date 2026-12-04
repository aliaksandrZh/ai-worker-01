namespace PiAgent.GithubSync;

/// <summary>
/// The sync's working-set seam (ADR-0010): the enabled registered repositories, resolved
/// fresh at the top of every poll cycle — a repository added, edited or disabled through
/// the /ui affects the next cycle with no restart. The Postgres implementation lives in
/// the AppHost composition (over the shared EF context factory); this module owns only
/// the shallow interface and the worker's use of it.
/// </summary>
public interface IRegisteredRepositorySource
{
    /// <summary>The enabled registered repositories, deterministically sorted (owner, name).</summary>
    Task<IReadOnlyList<SyncConfig.RepoConfig>> GetEnabledAsync(CancellationToken ct);
}
