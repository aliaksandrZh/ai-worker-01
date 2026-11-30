namespace PiAgent.Orchestration;

/// <summary>
/// Orchestrator policies (docs/orchestrator.md §4, mirrored in flows/README.md): applied
/// while processing events, never drawn as flow nodes.
/// </summary>
public sealed class OrchestrationOptions
{
    public const string SectionName = "Orchestrator";

    /// <summary>Minimum GitHub permission a command author must have (payload-resolved).</summary>
    public string MinCommandPermission { get; set; } = "write";

    /// <summary>Does a new implementation command require an approved plan?</summary>
    public bool PlanApprovalRequired { get; set; } = true;

    /// <summary>Do passing test results require manual user acceptance?</summary>
    public bool ManualAcceptanceRequired { get; set; }

    /// <summary>Review → fixing rounds before the Workflow parks.</summary>
    public int MaxReviewRounds { get; set; } = 3;

    /// <summary>Auto-retries of a failed Run before the Task parks.</summary>
    public int MaxRunRetries { get; set; } = 2;

    /// <summary>
    /// Default (PR-base) branch per repository, key "owner/name" — read from the config
    /// plane's repositories.json (optional default_branch per entry) at wiring time.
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
    /// Profiles that resume a parked Task by continuing the previous Run's pi session
    /// (config plane `profile_resume_session`): the resumed Run inherits the previous
    /// Run's SessionId and the worker mounts its session directory. Profiles absent
    /// from the map (or listed false) resume with a fresh session — the default.
    /// </summary>
    public IReadOnlyDictionary<string, bool> ProfileResumeSession { get; set; } =
        new Dictionary<string, bool>();
}
