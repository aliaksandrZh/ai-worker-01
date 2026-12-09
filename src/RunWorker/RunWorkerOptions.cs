using PiAgent.Events;
using PiAgent.Platform.Config;

namespace PiAgent.RunWorker;

/// <summary>The provisioning posture (ADR-0010): `direct` uses the host Docker daemon —
/// the default, keeping CI and stub runs unchanged; `incus` provisions one VM per Workflow,
/// gated by the Incus readiness check.</summary>
public enum ProvisionMode
{
    Direct,
    Incus,
}

/// <summary>
/// The Run Worker's Settings group (ADR-0011, docs/settings.md): the global knobs — the
/// watchdog's budget, the agent network, the callback base, the image tag, and the
/// provisioning plane's paths, posture and the stub's scenario levers — read from
/// `deploy/config/settings.json`. No defaults; a missing or invalid key is an explicit
/// error naming `RunWorker:<Key>` (there are no defaults in code). The provisioning
/// posture is read once at registration and pinned (ADR-0010: a mid-run flip must not
/// move provisioning between the host daemon and the VM).
/// </summary>
public sealed class RunWorkerOptions
{
    public const string SectionName = "RunWorker";

    /// <summary>Compose network agent containers join.</summary>
    public string AgentNetwork { get; set; } = "";    // required key; the initializer only satisfies nullability

    /// <summary>The app host address as reachable from agent containers (the events endpoint).
    /// Direct mode only: incus mode derives the per-VM callback base from the bridge gateway
    /// and <see cref="IncusCallbackPort"/> (docs/run-worker.md, the workflow's VM).</summary>
    public string CallbackBaseUrl { get; set; } = ""; // required key; the initializer only satisfies nullability

    /// <summary>Agent image tag (agent-{profile}:{tag}); the Taskfile builds :latest — idempotent overwrite, no version tags.</summary>
    public string ImageTag { get; set; } = "";        // required key; the initializer only satisfies nullability

    /// <summary>Watchdog ceiling per Run (seconds).</summary>
    public int RunTimeoutSeconds { get; set; }

    /// <summary>How long after a container's exit the watchdog still expects the terminal callback (seconds).</summary>
    public int StopGraceSeconds { get; set; }

    /// <summary>The uid agent containers run as — the per-Run tree's writable dirs are chowned to it.</summary>
    public long ContainerUserId { get; set; }

    /// <summary>The idle VM sweep's period (seconds, ticket #111): how often the incus-mode
    /// sweeper looks for RUNNING registry-known VMs with no in-flight run. The sweep is a
    /// safety net — the settle-stops (ticket #98) remain the primary, instantaneous stop.</summary>
    public int IdleSweepSeconds { get; set; }

    /// <summary>How long a RUNNING VM may sit with no in-flight run before the idle sweep
    /// stops it (minutes, ticket #111), anchored at the workflow's last settle. The minutes
    /// scale is the fresh-claim guard: a Run's registry row appears seconds after its VM
    /// starts, so a sweep threshold this large cannot race a provisioning flow. A deferred
    /// run_scheduled (behind the capacity limit, ticket #106) is intentionally stoppable —
    /// its claim's EnsureRunningAsync starts the VM back and frees the capacity slot.</summary>
    public int IdleVmStopMinutes { get; set; }

    /// <summary>How long a newly started agent container may take to become running (seconds).</summary>
    public int ContainerStartTimeoutSeconds { get; set; }

    /// <summary>The interval the provisioner polls a starting container's state (seconds).</summary>
    public int ContainerStatusPollIntervalSeconds { get; set; }

    /// <summary>The watchdog sweep's cadence (seconds).</summary>
    public int WatchdogPollIntervalSeconds { get; set; }

    public static void Validate(RunWorkerOptions options)
    {
        if (options.RunTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: RunWorker:RunTimeoutSeconds must be a positive integer");
        if (options.StopGraceSeconds < 0)
            throw new ConfigException("configuration error: RunWorker:StopGraceSeconds must not be negative");
        if (options.ContainerUserId < 0)
            throw new ConfigException("configuration error: RunWorker:ContainerUserId must not be negative");
        if (options.IdleSweepSeconds <= 0)
            throw new ConfigException("configuration error: RunWorker:IdleSweepSeconds must be a positive integer");
        if (options.IdleVmStopMinutes <= 0)
            throw new ConfigException("configuration error: RunWorker:IdleVmStopMinutes must be a positive integer");
        if (options.ContainerStartTimeoutSeconds <= 0)
            throw new ConfigException("configuration error: RunWorker:ContainerStartTimeoutSeconds must be a positive integer");
        if (options.ContainerStatusPollIntervalSeconds <= 0)
            throw new ConfigException("configuration error: RunWorker:ContainerStatusPollIntervalSeconds must be a positive integer");
        if (options.WatchdogPollIntervalSeconds <= 0)
            throw new ConfigException("configuration error: RunWorker:WatchdogPollIntervalSeconds must be a positive integer");
        if (string.IsNullOrWhiteSpace(options.AgentNetwork))
            throw new ConfigException("configuration error: RunWorker:AgentNetwork must be a non-empty network name");
        if (string.IsNullOrWhiteSpace(options.CallbackBaseUrl))
            throw new ConfigException("configuration error: RunWorker:CallbackBaseUrl must be a non-empty base URL");
        if (string.IsNullOrWhiteSpace(options.ImageTag))
            throw new ConfigException("configuration error: RunWorker:ImageTag must be a non-empty tag");
        if (string.IsNullOrWhiteSpace(options.WorkspaceRoot))
            throw new ConfigException("configuration error: RunWorker:WorkspaceRoot must be a non-empty path");
        if (string.IsNullOrWhiteSpace(options.StubBehavior))
            throw new ConfigException("configuration error: RunWorker:StubBehavior must be a non-empty lever value");
        if (options.IncusCallbackPort <= 0)
            throw new ConfigException("configuration error: RunWorker:IncusCallbackPort must be a positive integer");
        // WorkspaceHostRoot / SecretsHostDir / SecretsDir stay unvalidated: empty is a
        // designed posture — the host bind sources fall back to the container-view values,
        // and an unconfigured secrets dir fails a secret-carrying Run closed at
        // provisioning (secret_missing) instead of starting without them.
    }

    /// <summary>
    /// The worker's own view of the per-Run tree root — the compose bind TARGET
    /// (`/var/lib/pi-agent/runs`), paired with the mounts the compose file declares.
    /// </summary>
    public string WorkspaceRoot { get; set; } = "";

    /// <summary>
    /// ABSOLUTE HOST path of the workspace root — the bind SOURCE the host docker daemon
    /// resolves when the per-Run tree is mounted into the agent container. The worker writes
    /// the tree through <see cref="WorkspaceRoot"/> (its own container view) but binds from
    /// here; the two are the same directory when the app host runs on the host. Empty =
    /// <see cref="WorkspaceRoot"/>.
    /// </summary>
    public string WorkspaceHostRoot { get; set; } = "";

    /// <summary>
    /// The worker's own view of the host-managed secret files — the compose bind TARGET
    /// (`/etc/pi-agent/secrets`), paired like the workspace root.
    /// </summary>
    public string SecretsDir { get; set; } = "";

    /// <summary>
    /// ABSOLUTE HOST path of the host-managed secret files — the bind SOURCE for
    /// `/run/secrets/<name>` mounts (resolved by the host docker daemon, never read by the
    /// worker). Empty = secret mounts are not configured; a Run carrying secret names then
    /// fails closed at provisioning (secret_missing) instead of starting without them.
    /// </summary>
    public string SecretsHostDir { get; set; } = "";

    /// <summary>`direct` or `incus` (ADR-0010) — the provisioning posture: it is read once
    /// at registration and pinned, so a mid-run flip never moves provisioning between the
    /// host daemon and the VM. The committed file carries the machine's posture; env keeps
    /// the override channel while compose still forwards it.</summary>
    public ProvisionMode ProvisionMode { get; set; }

    /// <summary>
    /// The stub's scenario lever (succeed | no_completion | escalate | ...), exported as
    /// STUB_BEHAVIOR so the failure/needs-human paths stay drivable through the stack. Only
    /// the stub reads it; real profiles ignore the lever.
    /// </summary>
    public string StubBehavior { get; set; } = "";

    /// <summary>
    /// The stub's worker_loop spec-approval gate (the `worker_loop` lever parks on the
    /// decision request after publishing the spec when this is on). Only the stub reads
    /// it; it simulates the azh-worker profile setting `require_spec_approval`.
    /// </summary>
    public bool StubSpecApproval { get; set; }

    /// <summary>The port the app host's HTTP surface is published on the Incus bridge
    /// interface (incus mode — deploy/compose.incus.yaml): the per-VM callback base URL is
    /// `http://<bridge-gateway>:<this>`.</summary>
    public int IncusCallbackPort { get; set; }
}

/// <summary>In-flight Run state for the worker (recovered lazily by container labels).</summary>
public sealed record RunEntry(
    long RunId,
    Guid WorkflowId,
    RunInput Input,
    string ContainerName,
    string Token,
    DateTime StartedUtc)
{
    public string Image => $"agent-{Input.Profile}";
}
