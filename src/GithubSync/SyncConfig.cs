using PiAgent.Platform.Config;

namespace PiAgent.GithubSync;

/// <summary>
/// Sync configuration: the registered repositories (the repository registry in Postgres,
/// ADR-0011 — filled in at wiring time by the service extension) + the bot identity
/// (config plane system.json's `github.bot_login`).
/// </summary>
public sealed class SyncConfig
{
    public IReadOnlyList<RepoConfig> Repositories { get; init; } = [];
    public string BotLogin { get; init; } = "";
    public int PollIntervalSeconds { get; init; } = 60;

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
