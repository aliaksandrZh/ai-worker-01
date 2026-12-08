namespace PiAgent.Orchestration;

/// <summary>
/// Orchestrator policies: applied while processing events, never drawn as flow nodes.
/// The deterministic supervisor's knobs — admission, one active run, retries.
/// </summary>
public sealed class OrchestrationOptions
{
    public const string SectionName = "Orchestrator";

    /// <summary>Minimum GitHub permission a command author must have (payload-resolved).</summary>
    public string MinCommandPermission { get; set; } = "write";

    /// <summary>
    /// The agent profile every Run runs on — the single worker profile that owns the whole
    /// delivery loop (ADR-0007); the PoC profiles are deleted.
    /// </summary>
    public string WorkerProfile { get; set; } = "azh-worker";

    /// <summary>Auto-retries of a failed Run before the Workflow parks for a human.</summary>
    public int MaxRunRetries { get; set; } = 2;

    /// <summary>
    /// Default (PR-base) branch per repository, key "owner/name" — read from the
    /// repository registry in Postgres (the optional default_branch per row) at wiring time.
    /// </summary>
    public IReadOnlyDictionary<string, string> DefaultBranches { get; set; } =
        new Dictionary<string, string>();

    /// <summary>The default branch for a repository with no config entry.</summary>
    public string DefaultBranchFallback { get; set; } = "main";

    /// <summary>
    /// Profile secret NAMES per agent profile (config plane `profile_secrets`): frozen into
    /// run_scheduled; the Run Worker binds the host-managed files read-only at
    /// /run/secrets/&lt;name&gt;. Only names travel through configuration — values never do.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ProfileSecrets { get; set; } =
        new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>
    /// The fixed Status label vocabulary (GLOSSARY "Status label"): the worker reports one
    /// of these via report_progress; unknown statuses are logged and never published.
    /// The vocabulary is configuration (bound from the Orchestrator section).
    /// </summary>
    public IReadOnlyList<string> StatusLabels { get; set; } =
    [
        "grilling", "writing-spec", "implementing", "verifying", "delivered",
    ];

    /// <summary>
    /// The overlay label applied whenever a Workflow parks waiting_for_human and removed
    /// on /resume; it overlays the current status label, which stays on the issue.
    /// </summary>
    public string AwaitingUserLabel { get; set; } = "awaiting-user";

    /// <summary>
    /// Profiles whose resumed Run continues the previous Run's pi session (config plane
    /// `profile_resume_session`): the resumed Run inherits the previous Run's SessionId
    /// and the worker mounts its session directory. Profiles absent from the map (or
    /// listed false) resume with a fresh session — the default. Session continuation is
    /// required for the worker model's handoff resume (proposal §6), so the worker profile
    /// is the built-in default; system.json can override.
    /// </summary>
    public IReadOnlyDictionary<string, bool> ProfileResumeSession { get; set; } =
        new Dictionary<string, bool> { ["azh-worker"] = true };
}
