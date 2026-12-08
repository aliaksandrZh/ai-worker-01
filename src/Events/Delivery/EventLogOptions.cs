using PiAgent.Platform.Config;

namespace PiAgent.Events.Delivery;

/// <summary>
/// The EventLog Settings group (ADR-0011): the delivery tuning (docs/eventlog.md
/// "Configuration knobs") — poll cadence, visibility timeout, max attempts, claim batch —
/// read from the settings file. No defaults: a missing or invalid key is an explicit error
/// naming the key. The connection string is not a settings-file key — it stays
/// ConnectionStrings:DefaultDb (docs/eventlog.md).
/// </summary>
public sealed class EventLogOptions
{
    public const string SectionName = "EventLog";

    /// <summary>Poll cadence for all consumers (seconds).</summary>
    public int PollIntervalSeconds { get; init; }

    /// <summary>How long a claimed event stays invisible to other claims (seconds).</summary>
    public int VisibilityTimeoutSeconds { get; init; }

    /// <summary>Deliveries before an event moves to the dead-letter store.</summary>
    public int MaxAttempts { get; init; }

    /// <summary>Events claimed per loop iteration.</summary>
    public int Batch { get; init; }

    public static void Validate(EventLogOptions options)
    {
        if (options.PollIntervalSeconds <= 0)
            throw new ConfigException("configuration error: EventLog:PollIntervalSeconds must be a positive integer");
        if (options.VisibilityTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: EventLog:VisibilityTimeoutSeconds must be a positive integer");
        if (options.MaxAttempts <= 0)
            throw new ConfigException("configuration error: EventLog:MaxAttempts must be a positive integer");
        if (options.Batch <= 0)
            throw new ConfigException("configuration error: EventLog:Batch must be a positive integer");
    }
}
