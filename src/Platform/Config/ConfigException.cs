namespace PiAgent.Platform.Config;

/// <summary>
/// Startup configuration error shared by every host: unset/missing/malformed configuration must
/// abort host startup with a diagnosable message naming the env var, file path, or knob — never the
/// secret content. Replaces the former per-host one-liners
/// (PollerConfigException / OutboxWorkerConfigException); no host catches its own config errors,
/// so the shared type is behaviorally identical.
/// </summary>
public sealed class ConfigException : Exception
{
    public ConfigException(string message) : base(message) { }

    public ConfigException(string message, Exception inner) : base(message, inner) { }
}
