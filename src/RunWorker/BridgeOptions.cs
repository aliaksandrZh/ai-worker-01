using PiAgent.Platform.Config;

namespace PiAgent.RunWorker;

/// <summary>
/// The Runtime Bridge's Settings group (ADR-0011, ticket #132): the operational settings the
/// agent container runs on, read from the settings file and injected into the agent
/// container by the Run Worker as env (PI_* / BRIDGE_* / GIT_* / AGENT_* / CC_* / STUB_*).
/// The image carries no second copy: the bridge, the entry, the MCP server and the stub read
/// the injected env and fail loudly when a value is missing. The paths double as the
/// container bind targets the worker composes, so mounts and runtime can never disagree.
/// </summary>
public sealed class BridgeOptions
{
    public const string SectionName = "Bridge";

    /// <summary>The HTTP delivery timeout for the callback requests (seconds).</summary>
    public int HttpDeliveryTimeoutSeconds { get; set; }

    /// <summary>The retry backoff sequence for spooled events (seconds, escalating).</summary>
    public int[] RetryBackoffSeconds { get; set; } = [];

    /// <summary>The retry interval for terminal (never-dropped) events (seconds).</summary>
    public int TerminalRetryIntervalSeconds { get; set; }

    /// <summary>The delay when the spool is empty (ms).</summary>
    public int EmptySpoolPollIntervalMs { get; set; }

    /// <summary>The RPC command response timeout (ms).</summary>
    public int RpcCommandTimeoutMs { get; set; }

    /// <summary>The graceful-stop settle wait budget (ms).</summary>
    public int StopSettleWaitMs { get; set; }

    /// <summary>The stdin-close grace budget of the stop sequence (ms).</summary>
    public int StdinGraceMs { get; set; }

    /// <summary>The SIGTERM grace budget of the stop sequence (ms).</summary>
    public int SigtermGraceMs { get; set; }

    /// <summary>The child-process termination poll interval (ms).</summary>
    public int ChildProcessPollIntervalMs { get; set; }

    /// <summary>The child-process termination wait budget (ms).</summary>
    public int ChildProcessWaitIntervalMs { get; set; }

    /// <summary>The Run input file's container path — also the worker's bind target.</summary>
    public string InputFile { get; set; } = "";      // required key; the initializer only satisfies nullability

    /// <summary>The workspace directory's container path — also the worker's bind target.</summary>
    public string Workspace { get; set; } = "";      // required key; the initializer only satisfies nullability

    /// <summary>The session directory's container path — also the worker's bind target.</summary>
    public string SessionDir { get; set; } = "";     // required key; the initializer only satisfies nullability

    /// <summary>The logs directory's container path — also the worker's bind target.</summary>
    public string LogsDir { get; set; } = "";        // required key; the initializer only satisfies nullability

    /// <summary>The spool directory's container path — also the worker's bind target.</summary>
    public string SpoolDir { get; set; } = "";       // required key; the initializer only satisfies nullability

    /// <summary>The combined per-Run log cap (MiB).</summary>
    public int MaxLogMb { get; set; }

    /// <summary>The agent commits' git author name (the entry sets it for branch-continue runs).</summary>
    public string GitAuthorName { get; set; } = "";  // required key; the initializer only satisfies nullability

    /// <summary>The agent commits' git author email.</summary>
    public string GitAuthorEmail { get; set; } = ""; // required key; the initializer only satisfies nullability

    /// <summary>The MCP server's fallback manifest path (no CLI argument).</summary>
    public string AgentManifest { get; set; } = "";  // required key; the initializer only satisfies nullability

    /// <summary>The workspace completion guard's workspace; empty = the guard stays off
    /// (deliberate: the azh-worker's clarify/spec runs settle without a pushed branch).</summary>
    public string CcCompletionGuard { get; set; } = "";

    /// <summary>Test switch: keeps the stub process alive after a scenario settles (tests only).</summary>
    public bool StubStayAlive { get; set; }

    public static void Validate(BridgeOptions options)
    {
        Positive(nameof(HttpDeliveryTimeoutSeconds), options.HttpDeliveryTimeoutSeconds);
        Positive(nameof(TerminalRetryIntervalSeconds), options.TerminalRetryIntervalSeconds);
        Positive(nameof(EmptySpoolPollIntervalMs), options.EmptySpoolPollIntervalMs);
        Positive(nameof(RpcCommandTimeoutMs), options.RpcCommandTimeoutMs);
        Positive(nameof(StopSettleWaitMs), options.StopSettleWaitMs);
        Positive(nameof(StdinGraceMs), options.StdinGraceMs);
        Positive(nameof(SigtermGraceMs), options.SigtermGraceMs);
        Positive(nameof(ChildProcessPollIntervalMs), options.ChildProcessPollIntervalMs);
        Positive(nameof(ChildProcessWaitIntervalMs), options.ChildProcessWaitIntervalMs);
        Positive(nameof(MaxLogMb), options.MaxLogMb);
        if (options.RetryBackoffSeconds.Length == 0
            || options.RetryBackoffSeconds.Any(s => s <= 0))
            throw new ConfigException(
                "configuration error: Bridge:RetryBackoffSeconds must be a non-empty sequence of positive integers");
        foreach (var name in new[] { nameof(InputFile), nameof(Workspace), nameof(SessionDir), nameof(LogsDir), nameof(SpoolDir) })
        {
            var value = (string?)typeof(BridgeOptions).GetProperty(name)!.GetValue(options);
            if (string.IsNullOrWhiteSpace(value) || !value.StartsWith('/'))
                throw new ConfigException($"configuration error: Bridge:{name} must be an absolute container path");
        }
        foreach (var name in new[] { nameof(GitAuthorName), nameof(GitAuthorEmail), nameof(AgentManifest) })
        {
            var value = (string?)typeof(BridgeOptions).GetProperty(name)!.GetValue(options);
            if (string.IsNullOrWhiteSpace(value))
                throw new ConfigException($"configuration error: Bridge:{name} must be a non-empty value");
        }
    }

    private static void Positive(string key, int value)
    {
        if (value <= 0)
            throw new ConfigException($"configuration error: Bridge:{key} must be a positive integer");
    }
}
