using PiAgent.Platform.Config;

namespace PiAgent.Platform.GitHub;

/// <summary>
/// The GitHub Settings group (ADR-0011, ticket #132): the HTTP client settings both GitHub
/// adapters share — the sync's read client and the Publisher's write client. Read from the
/// settings file — no defaults: a missing or invalid key is an explicit error naming the key.
/// </summary>
public sealed class GitHubOptions
{
    public const string SectionName = "GitHub";

    /// <summary>The HTTP timeout shared by every GitHub client (seconds).</summary>
    public int HttpTimeoutSeconds { get; set; }

    public static void Validate(GitHubOptions options)
    {
        if (options.HttpTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: GitHub:HttpTimeoutSeconds must be a positive integer");
    }
}
