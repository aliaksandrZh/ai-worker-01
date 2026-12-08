using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace PiAgent.Platform.Config;

/// <summary>
/// Registers a Settings-file group (ADR-0011) — the reading/validation machinery every group
/// reuses: binds `sectionName` of the settings file to T (a DTO without defaults), fails on a
/// missing key with an error naming `Section:Key`, and reloads on change so an IOptionsMonitor
/// consumer reads the edited value at the point of use without a restart. Validation runs when
/// the group is first read — a hosted service reading it at startup makes a missing or invalid
/// key fail host startup.
/// </summary>
public static class SettingsOptionsExtensions
{
    public static IServiceCollection AddSettingsGroup<T>(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName,
        Action<T>? validate = null)
        where T : class, new()
    {
        services.AddOptions();
        services.AddSingleton<IConfigureOptions<T>>(
            new ConfigureSettingsSection<T>(configuration.GetSection(sectionName), sectionName, validate));
        // the settings file's reload token invalidates the group: after every change the
        // OptionsMonitor re-invokes the Configure above, so the next read sees the new values
        services.AddSingleton<IOptionsChangeTokenSource<T>>(
            new SettingsReloadTokenSource<T>(configuration));
        return services;
    }

    /// <summary>
    /// One validated read of a Settings group at REGISTRATION time — for the decisions that
    /// are inherently registration-shaped (the worker gates decide which consumers this
    /// instance registers; the provisioning posture is pinned at registration, ADR-0010).
    /// The same bind/validation machinery as AddSettingsGroup — a missing or invalid key
    /// fails naming `Section:Key` — but no IOptions registration: a flip applies at the
    /// next host start, runtime consumers read their groups through the options monitor.
    /// </summary>
    public static T ReadSettingsSection<T>(
        this IConfiguration configuration, string sectionName, Action<T>? validate = null)
        where T : class, new()
    {
        var options = new T();
        BindValidated(configuration.GetSection(sectionName), sectionName, options, validate);
        return options;
    }

    private sealed class ConfigureSettingsSection<T>(
        IConfigurationSection section, string sectionName, Action<T>? validate) : IConfigureOptions<T>
        where T : class, new()
    {
        public void Configure(T options) => BindValidated(section, sectionName, options, validate);
    }

    private static void BindValidated<T>(
        IConfigurationSection section, string sectionName, T options, Action<T>? validate)
        where T : class, new()
    {
        RequireKeys(section, typeof(T), sectionName);
        try
        {
            section.Bind(options);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException)
        {
            throw new ConfigException(ex.Message, ex);
        }
        validate?.Invoke(options);
    }

    // every DTO property is an explicit key: a missing one is an error naming `Section:Key`
    // — there are no defaults (ADR-0011). Nested classes recurse; collections bind through,
    // their key-level checks stay the group's own concern.
    private static void RequireKeys(IConfigurationSection section, Type type, string path)
    {
        foreach (var property in type.GetProperties())
        {
            var keyPath = $"{path}:{property.Name}";
            if (IsScalar(property.PropertyType))
            {
                if (section[property.Name] is null)
                    throw new ConfigException($"configuration error: {keyPath} is missing from the settings file");
            }
            else if (property.PropertyType.IsClass && !IsCollection(property.PropertyType))
            {
                var nested = section.GetSection(property.Name);
                if (!nested.Exists())
                    throw new ConfigException($"configuration error: {keyPath} is missing from the settings file");
                RequireKeys(nested, property.PropertyType, keyPath);
            }
        }
    }

    // collections (arrays, IReadOnlyList<T>, …) bind through the config binder as a
    // whole: their elements carry no settings keys, so the key-level checks stay the
    // group's own validation concern (e.g. StatusLabels, RetryBackoffSeconds)
    private static bool IsCollection(Type type) =>
        typeof(System.Collections.IEnumerable).IsAssignableFrom(type);

    private static bool IsScalar(Type type) =>
        type.IsPrimitive || type.IsEnum
        || type == typeof(string) || type == typeof(decimal)
        || type == typeof(DateTime) || type == typeof(DateTimeOffset)
        || type == typeof(TimeSpan) || type == typeof(Guid);

    private sealed class SettingsReloadTokenSource<TOptions>(IConfiguration configuration)
        : IOptionsChangeTokenSource<TOptions>
    {
        public string Name => Options.DefaultName;

        public IChangeToken GetChangeToken() => configuration.GetReloadToken();
    }
}
