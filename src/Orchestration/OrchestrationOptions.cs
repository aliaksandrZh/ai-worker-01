using PiAgent.Platform.Config;
using PiAgent.Platform.Secrets;

namespace PiAgent.Orchestration;

/// <summary>
/// Orchestrator policies: applied while processing events, never drawn as flow nodes.
/// The deterministic supervisor's knobs — admission, one active run, retries.
/// The Orchestrator Settings group (ADR-0011): bound from the settings file — no defaults,
/// a missing or invalid key is an explicit error naming `Orchestrator:Key` (Validate).
/// </summary>
public sealed class OrchestrationOptions
{
    public const string SectionName = "Orchestrator";

    /// <summary>Minimum GitHub permission a command author must have (payload-resolved).</summary>
    public string MinCommandPermission { get; set; } = "";   // required key; the initializer only satisfies nullability

    /// <summary>
    /// The agent profile every Run runs on — the single worker profile that owns the whole
    /// delivery loop (ADR-0007); the PoC profiles are deleted. A profile NAME, not agent settings.
    /// </summary>
    public string WorkerProfile { get; set; } = "";

    /// <summary>Auto-retries of a failed Run before the Workflow parks for a human.</summary>
    public int MaxRunRetries { get; set; }

    /// <summary>
    /// Default (PR-base) branch per repository, key "owner/name" — NOT a settings key: the
    /// repository registry lives in Postgres (ADR-0011); the wiring fills the map
    /// (AddOrchestrator's PostConfigure).
    /// </summary>
    public IReadOnlyDictionary<string, string> DefaultBranches { get; set; } = null!;

    /// <summary>The default branch for a repository with no registry branch.</summary>
    public string DefaultBranchFallback { get; set; } = "";

    /// <summary>
    /// Profile secret NAMES per agent profile: frozen into run_scheduled; the Run Worker
    /// binds the host-managed files read-only at /run/secrets/&lt;name&gt;. Only names travel
    /// through configuration — values never do.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ProfileSecrets { get; set; } = null!;

    /// <summary>
    /// The fixed Status label vocabulary (GLOSSARY "Status label"): the worker reports one
    /// of these via report_progress; unknown statuses are logged and never published.
    /// </summary>
    public IReadOnlyList<string> StatusLabels { get; set; } = null!;

    /// <summary>
    /// The overlay label applied whenever a Workflow parks waiting_for_human and removed
    /// on /resume; it overlays the current status label, which stays on the issue.
    /// </summary>
    public string AwaitingUserLabel { get; set; } = "";

    /// <summary>
    /// Profiles whose resumed Run continues the previous Run's pi session: the resumed Run
    /// inherits the previous Run's SessionId and the worker mounts its session directory.
    /// Profiles absent from the map (or listed false) resume with a fresh session — the
    /// default. Session continuation is required for the worker model's handoff resume
    /// (proposal §6).
    /// </summary>
    public IReadOnlyDictionary<string, bool> ProfileResumeSession { get; set; } = null!;

    /// <summary>
    /// The group's key-level checks (ADR-0011): the machinery checks the scalar keys, the
    /// collections and the value grammars are this group's own concern. Names only —
    /// secret values never enter configuration.
    /// </summary>
    public static void Validate(OrchestrationOptions options)
    {
        if (!Permissions.IsValid(options.MinCommandPermission))
            throw new ConfigException(
                $"configuration error: {SectionName}:MinCommandPermission " +
                $"'{options.MinCommandPermission}' must be a GitHub permission tier (read, triage, write, maintain, admin)");
        if (string.IsNullOrWhiteSpace(options.WorkerProfile))
            throw new ConfigException($"configuration error: {SectionName}:WorkerProfile must be a non-empty profile name");
        if (options.MaxRunRetries < 0)
            throw new ConfigException($"configuration error: {SectionName}:MaxRunRetries must be a non-negative integer");
        if (string.IsNullOrWhiteSpace(options.DefaultBranchFallback))
            throw new ConfigException($"configuration error: {SectionName}:DefaultBranchFallback must be a non-empty branch name");
        if (string.IsNullOrWhiteSpace(options.AwaitingUserLabel))
            throw new ConfigException($"configuration error: {SectionName}:AwaitingUserLabel must be a non-empty label");

        if (options.ProfileSecrets is null)
            throw new ConfigException($"configuration error: {SectionName}:ProfileSecrets is missing from the settings file");
        foreach (var (profile, names) in options.ProfileSecrets)
            foreach (var name in names)
                if (ProfileSecretName.Validate(name) is { } error)
                    throw new ConfigException(
                        $"configuration error: {SectionName}:ProfileSecrets[{profile}]: {error} (names only — values never travel through configuration)");

        if (options.StatusLabels is not { Count: > 0 })
            throw new ConfigException($"configuration error: {SectionName}:StatusLabels must be a non-empty Status label vocabulary");
        foreach (var label in options.StatusLabels)
            if (string.IsNullOrWhiteSpace(label))
                throw new ConfigException($"configuration error: {SectionName}:StatusLabels must not contain a blank label");

        if (options.ProfileResumeSession is null)
            throw new ConfigException($"configuration error: {SectionName}:ProfileResumeSession is missing from the settings file");
    }
}
