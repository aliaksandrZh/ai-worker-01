namespace PiAgent.Platform.Config;

/// <summary>One worker's gate (docs/eventlog.md invariant 7): whether this host instance
/// registers the consumer. The gate value itself is the whole setting.</summary>
public sealed class WorkerGate
{
    public bool Enabled { get; set; }
}

/// <summary>
/// The worker gates' Settings group (ADR-0011, docs/eventlog.md invariant 7): which
/// EventLog consumers this host instance runs. The decision is inherently
/// registration-shaped — the gate is read once at registration (through the same
/// validated bind, <c>ReadSettingsSection</c>): a flip applies at the next host start,
/// there is no runtime re-read to monitor.
/// </summary>
public sealed class WorkersOptions
{
    public const string SectionName = "Workers";

    public WorkerGate Orchestrator { get; set; } = new();
    public WorkerGate Publisher { get; set; } = new();
    public WorkerGate GithubSync { get; set; } = new();
    public WorkerGate RunWorker { get; set; } = new();
}
