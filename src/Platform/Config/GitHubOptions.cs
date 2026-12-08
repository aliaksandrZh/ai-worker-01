using PiAgent.Platform.Config;

namespace PiAgent.Platform.GitHub;

/// <summary>
/// The GitHub Settings group (ADR-0011, ticket #132): the HTTP client settings both GitHub
/// adapters share — the sync's read client and the Publisher's write client — plus the
/// secret-file PATHS (ADR-0001: the credentials stay in the host-managed secret files;
/// only the paths are configuration, paired with the compose secrets bind). Read from the
/// settings file — no defaults: a missing or invalid key is an explicit error naming the key.
/// </summary>
public sealed class GitHubOptions
{
    public const string SectionName = "GitHub";

    /// <summary>The HTTP timeout shared by every GitHub client (seconds).</summary>
    public int HttpTimeoutSeconds { get; set; }

    /// <summary>The sync's read credential — the fine-grained read-only PAT's file path.</summary>
    public string SyncPatFile { get; set; } = "";

    /// <summary>The Publisher's write credential — the repo-scoped contents+write PAT's file path.</summary>
    public string WritePatFile { get; set; } = "";

    public static void Validate(GitHubOptions options)
    {
        if (options.HttpTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: GitHub:HttpTimeoutSeconds must be a positive integer");
        if (string.IsNullOrWhiteSpace(options.SyncPatFile))
            throw new ConfigException("configuration error: GitHub:SyncPatFile must be a non-empty secret file path");
        if (string.IsNullOrWhiteSpace(options.WritePatFile))
            throw new ConfigException("configuration error: GitHub:WritePatFile must be a non-empty secret file path");
    }
}
