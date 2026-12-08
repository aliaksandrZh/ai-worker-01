using PiAgent.Platform.Config;

namespace PiAgent.GithubSync;

/// <summary>
/// The GithubSync Settings group (ADR-0011): the poll cadence and the bot identity, read from
/// the settings file — no defaults: a missing or invalid key is an explicit error naming the key.
/// </summary>
public sealed class GithubSyncOptions
{
    public const string SectionName = "GithubSync";

    /// <summary>Seconds between sync cycles; read per cycle, so an edited settings file applies on the next loop iteration.</summary>
    public int PollIntervalSeconds { get; init; }

    /// <summary>The bot's GitHub login — command mentions only this user.</summary>
    public string BotLogin { get; init; } = "";   // required key; the initializer only satisfies nullability

    /// <summary>The REST page size (per_page) the read API uses for issues, comments and reviews.</summary>
    public int PageSize { get; init; }

    public static void Validate(GithubSyncOptions options)
    {
        if (options.PollIntervalSeconds <= 0)
            throw new ConfigException("configuration error: GithubSync:PollIntervalSeconds must be a positive integer");
        if (options.PageSize <= 0)
            throw new ConfigException("configuration error: GithubSync:PageSize must be a positive integer");
        if (string.IsNullOrWhiteSpace(options.BotLogin))
            throw new ConfigException("configuration error: GithubSync:BotLogin must be a non-empty login");
    }
}
