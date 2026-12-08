namespace PiAgent.GithubSync;

/// <summary>
/// The sync's registered repositories — the repository registry in Postgres (ADR-0011),
/// filled in at wiring time by the service extension. The GithubSync Settings group
/// (poll cadence, bot login) lives in GithubSyncOptions — the settings file (ADR-0011).
/// </summary>
public sealed class SyncConfig
{
    public IReadOnlyList<RepoConfig> Repositories { get; init; } = [];

    public sealed record RepoConfig(string Owner, string Name);
}
