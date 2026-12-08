using PiAgent.Platform.Config;

namespace PiAgent.GithubSync;

/// <summary>
/// The sync's repositories from the config plane. The GithubSync Settings group (poll cadence,
/// bot login) lives in GithubSyncOptions — the settings file (ADR-0011).
/// </summary>
public sealed class SyncConfig
{
    public IReadOnlyList<RepoConfig> Repositories { get; init; } = [];

    public sealed record RepoConfig(string Owner, string Name);

    public static SyncConfig Read(string configDir)
    {
        var repositories = ConfigJson.Read<RepositoriesRoot>(Path.Combine(configDir, "repositories.json"));

        var repos = new List<RepoConfig>();
        foreach (var entry in repositories?.Repositories ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry.Owner) || string.IsNullOrWhiteSpace(entry.Name))
                continue;
            if (entry.Enabled ?? true)
                repos.Add(new RepoConfig(entry.Owner, entry.Name));
        }

        return new SyncConfig { Repositories = [.. repos] };
    }

    private sealed class RepositoriesRoot
    {
        public List<RepoEntry> Repositories { get; init; } = [];
    }

    private sealed class RepoEntry
    {
        public string Owner { get; init; } = "";
        public string Name { get; init; } = "";
        public bool? Enabled { get; init; }
    }
}
