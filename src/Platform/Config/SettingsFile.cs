using Microsoft.Extensions.Configuration;

namespace PiAgent.Platform.Config;

/// <summary>
/// The settings file (ADR-0011): `settings.json` in the config plane (PI_AGENT_CONFIG_DIR) —
/// the single home of system (global) settings. Committed to the repo, every value explicit,
/// reloaded on change so an edit to the mounted file applies without a restart. Registered
/// once per host before any Settings group binds it; a missing file fails host startup naming
/// the path (nothing generates the file).
/// </summary>
public static class SettingsFile
{
    public static IConfigurationBuilder AddSettingsFile(this IConfigurationBuilder builder, string? configDir)
    {
        return builder.AddJsonFile(
            Path.Combine(configDir ?? "config", "settings.json"),
            optional: false,
            reloadOnChange: true);
    }
}
