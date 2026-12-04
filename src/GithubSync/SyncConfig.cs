using PiAgent.Platform.Config;

namespace PiAgent.GithubSync;

/// <summary>
/// Sync configuration (config plane): the bot identity only. The working set is NOT
/// config plane — it resolves from the database's registered repositories each poll
/// cycle (IRegisteredRepositorySource, ADR-0010). The former repositories.json read
/// is deleted with the file itself.
/// </summary>
public sealed class SyncConfig
{
    public string BotLogin { get; init; } = "";
    public int PollIntervalSeconds { get; init; } = 60;

    /// <summary>One registered repository (owner + name) — the working-set entry shape.</summary>
    public sealed record RepoConfig(string Owner, string Name);

    public static SyncConfig Read(string configDir)
    {
        var system = ConfigJson.Read<SystemRoot>(Path.Combine(configDir, "system.json"));
        return new SyncConfig { BotLogin = system?.Github?.BotLogin ?? "" };
    }

    private sealed class SystemRoot
    {
        public GithubSection? Github { get; init; }
    }

    private sealed class GithubSection
    {
        public string BotLogin { get; init; } = "";
    }
}
