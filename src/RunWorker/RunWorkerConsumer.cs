using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Platform.Secrets;
using PiAgent.RunWorker.Docker;
using PiAgent.RunWorker.Incus;

namespace PiAgent.RunWorker;

/// <summary>
/// The run worker consumer (docs/run-worker.md): consumes run_scheduled / run_stop_requested /
/// AgentCallback, provisions the container, and settles terminal events. Terminal events are
/// never lost — the Bridge spools them; the watchdog covers crashes and timeouts.
/// </summary>
public sealed class RunWorkerConsumer(
    IContainerProvisionerSource provisioners,
    IEventLog log,
    IEventReader reader,
    RunRegistryStore registryStore,
    IWorkflowVmManager vmManager,
    IOptionsMonitor<RunWorkerOptions> settings,
    IOptionsMonitor<BridgeOptions> bridgeSettings,
    IOptions<RunWorkerOptions> pinnedOptions,
    IOptions<IncusOptions> incusOptions,
    ILogger<RunWorkerConsumer> logger) : IEventConsumer
{
    public Type[] Consumes { get; } = [typeof(RunScheduled), typeof(RunStopRequested), typeof(AgentCallback), typeof(WorkflowVmReleaseRequested)];

    public string Name => "RunWorker";

    public async Task HandleAsync(IEvent evt, int attempt, long causationId, CancellationToken ct)
    {
        switch (evt)
        {
            case RunScheduled scheduled:
                await StartRunAsync(scheduled, causationId, ct);
                break;

            case RunStopRequested stop:
                await StopRunAsync(stop, causationId, ct);
                break;

            case AgentCallback callback:
                await HandleCallbackAsync(callback, causationId, ct);
                break;

            case WorkflowVmReleaseRequested release:
                await HandleVmReleaseAsync(release, ct);
                break;
        }
    }

    /// <summary>The Runtime Bridge env the container runs on (Bridge group → env; ticket #132).
    /// The guard value stays unset when the settings leave it empty (deliberate: the
    /// azh-worker's clarify/spec runs settle without a pushed branch).</summary>
    private static IEnumerable<string> BridgeEnv(BridgeOptions bridge)
    {
        var env = new List<string>
        {
            $"PI_INPUT_FILE={bridge.InputFile}",
            $"PI_WORKSPACE={bridge.Workspace}",
            $"PI_SESSION_DIR={bridge.SessionDir}",
            $"PI_LOGS_DIR={bridge.LogsDir}",
            $"PI_SPOOL_DIR={bridge.SpoolDir}",
            $"PI_MAX_LOG_MB={bridge.MaxLogMb}",
            $"GIT_AUTHOR_NAME={bridge.GitAuthorName}",
            $"GIT_AUTHOR_EMAIL={bridge.GitAuthorEmail}",
            $"AGENT_MANIFEST={bridge.AgentManifest}",
            $"STUB_STAY_ALIVE={(bridge.StubStayAlive ? "true" : "false")}",
            $"BRIDGE_HTTP_DELIVERY_TIMEOUT_SECONDS={bridge.HttpDeliveryTimeoutSeconds}",
            $"BRIDGE_RETRY_BACKOFF_SECONDS={string.Join(",", bridge.RetryBackoffSeconds)}",
            $"BRIDGE_TERMINAL_RETRY_INTERVAL_SECONDS={bridge.TerminalRetryIntervalSeconds}",
            $"BRIDGE_EMPTY_SPOOL_POLL_INTERVAL_MS={bridge.EmptySpoolPollIntervalMs}",
            $"BRIDGE_RPC_COMMAND_TIMEOUT_MS={bridge.RpcCommandTimeoutMs}",
            $"BRIDGE_STOP_SETTLE_WAIT_MS={bridge.StopSettleWaitMs}",
            $"BRIDGE_STDIN_GRACE_MS={bridge.StdinGraceMs}",
            $"BRIDGE_SIGTERM_GRACE_MS={bridge.SigtermGraceMs}",
            $"BRIDGE_CHILD_PROCESS_POLL_INTERVAL_MS={bridge.ChildProcessPollIntervalMs}",
            $"BRIDGE_CHILD_PROCESS_WAIT_INTERVAL_MS={bridge.ChildProcessWaitIntervalMs}",
        };
        if (bridge.CcCompletionGuard.Length > 0)
            env.Add($"CC_COMPLETION_GUARD={bridge.CcCompletionGuard}");
        return env;
    }

    private async Task StartRunAsync(RunScheduled scheduled, long causationId, CancellationToken ct)
    {
        var runId = scheduled.RunId ?? throw new PermanentDeliveryException("run_scheduled carries no runId");
        // the VM capacity limit (ADR-0010 amendment #106): BEFORE any side effect — the run
        // tree, the secrets checks, the VM — a claim beyond the ceiling throws
        // DeferredDeliveryException: the runner releases the event unprocessed and it
        // re-claims every poll until a slot frees. Never a run_failed: a queued Run is a
        // queue, not a failure, and the retry budget and session must stay untouched.
        // Counted live from the daemon (including orphans), never from the registry.
        // Direct mode provisions no VMs and is never limited; 0 = unlimited. Direct mode
        // also never reads the Incus group: it validates on first read (ADR-0011) and a
        // direct-mode host carries no Incus env — the mode gate comes first.
        var runOptions = settings.CurrentValue; // point of use: an edited settings file applies to the next event
        // the posture is PINNED at registration (ADR-0010) — the pinned snapshot, never the
        // reload-aware monitor: a mid-run edit of the file must not move provisioning
        var pinned = pinnedOptions.Value;
        // the same pinned snapshot carries the provisioning plane's paths and the stub levers
        var machinePlane = pinned;
        if (pinned.ProvisionMode == ProvisionMode.Incus)
        {
            var incus = incusOptions.Value;
            if (incus.MaxActiveVms > 0)
            {
                var active = await vmManager.ActiveVmsAsync(ct);
                if (active >= incus.MaxActiveVms)
                {
                    logger.LogInformation(
                        "run {run} deferred: {active}/{max} Active VMs (Incus:MaxActiveVms)",
                        runId, active, incus.MaxActiveVms);
                    throw new DeferredDeliveryException();
                }
            }
        }
        // the Workflow id is guarded here, before any failure path can use it: a failure
        // (fail-closed validation, provisioning) appends RunFailed and stops the workflow's
        // VM — a redelivery must not turn the same malformed event into duplicate RunFaileds
        var workflowId = scheduled.WorkflowId ?? throw new PermanentDeliveryException("run_scheduled carries no workflowId");
        // the provisioning key (ADR-0009): one derivation in RunTree — the Run GUID when the
        // input carries one, the numeric run id for legacy rows. The tree dir, the binds,
        // the container name, the label and PI_RUN_ID all derive from this one value.
        var runKey = RunTree.ProvisioningKey(runId, scheduled.Input);
        var runDirName = RunTree.DirName(runId, scheduled.Input);
        RunTree.Ensure(machinePlane.WorkspaceRoot, runId, runOptions.ContainerUserId, scheduled.Input);

        // profile secrets (docs/run-worker.md invariant 5 — provisioning is internal):
        // the host-managed files bind read-only at /run/secrets/<name>; a name that does not
        // resolve to an existing file fails the Run BEFORE the container exists — the agent
        // would fail later with no hint (fail closed, the deleted Runtime API's rule).
        var secretBinds = new List<string>();
        foreach (var name in scheduled.Secrets ?? [])
        {
            var invalid = ProfileSecretName.Validate(name);
            if (invalid is not null)
            {
                await FailProvisioningAsync(scheduled, workflowId, runId, causationId, $"invalid secret reference: {invalid}", ct);
                return;
            }
            var managed = Path.Combine(machinePlane.SecretsDir, name);
            if (machinePlane.SecretsDir.Length > 0 && !File.Exists(managed))
            {
                await FailProvisioningAsync(scheduled, workflowId, runId, causationId,
                    $"secret_missing: profile secret '{name}' has no host-managed file under {machinePlane.SecretsDir}", ct);
                return;
            }
            if (machinePlane.SecretsDir.Length > 0 && new FileInfo(managed).Length == 0)
            {
                await FailProvisioningAsync(scheduled, workflowId, runId, causationId,
                    $"secret_missing: profile secret '{name}' exists but is empty; supply the host-managed secret value", ct);
                return;
            }
            secretBinds.Add($"{machinePlane.SecretsHostDir}/{name}:/run/secrets/{name}:ro");
        }

        var token = Guid.NewGuid().ToString("N");
        var containerName = $"pi-session-{runKey}";
        var entry = new RunEntry(runId, workflowId, scheduled.Input,
            containerName, token, DateTime.UtcNow);

        // entry env from the run input pointers (docs/run-worker.md "Run input (pointers v2)"):
        // one input contract — the Bridge renders the prompt from the same input.json
        var env = new List<string>
        {
            // the Run GUID (ADR-0009): the Bridge scopes its terminal, tool and heartbeat
            // eventIds by it — legacy rows keep the numeric id as the Bridge-facing key
            $"PI_RUN_ID={runKey}",
            // the globally unique pi session id: the Bridge opens pi
            // with it and scopes terminal eventIds by it. Rows created before the field existed
            // carry null — the run id keeps them bootable on the legacy, run-id-scoped identity.
            $"PI_SESSION_ID={scheduled.Input.SessionId ?? scheduled.RunId.ToString()}",
            $"PI_RUN_TOKEN={token}",
            $"PI_CALLBACK_BASE_URL={runOptions.CallbackBaseUrl}",
            $"GIT_CLONE_REPO={scheduled.Input.Owner}/{scheduled.Input.Repo}",
            $"GIT_CLONE_BRANCH={scheduled.Input.AgentBranch ?? scheduled.Input.DefaultBranch}",
            // the default branch as its own pointer: the pinned-review entry derives the review
            // base itself (merge-base origin/<default>, pinned head) — the run input has no base SHA
            $"GIT_DEFAULT_BRANCH={scheduled.Input.DefaultBranch}",
            // the stub's scenario levers (only the stub reads them; real profiles ignore them)
            $"STUB_BEHAVIOR={machinePlane.StubBehavior}",
            // the worker_loop lever's spec-approval gate: the stub's simulation of the
            // azh-worker profile setting `require_spec_approval`
            $"STUB_SPEC_APPROVAL={(machinePlane.StubSpecApproval ? "true" : "false")}",
        };
        // the Bridge settings read once per Run (point of use: an edited settings file
        // applies to the next event) — one snapshot drives BOTH the injected env and the
        // container binds, so a mid-Run file edit can never split them
        var bridge = bridgeSettings.CurrentValue;
        // the Runtime Bridge's operational settings (Bridge group, ticket #132): injected
        // here so the image carries no second copy — the bridge, entry, MCP server and
        // stub read env and fail loudly when a value is missing.
        env.AddRange(BridgeEnv(bridge));
        if (scheduled.Input.ReviewHeadSha is { } headSha)
            env.Add($"REVIEW_HEAD_SHA={headSha}");
        if (scheduled.Input.PrNumber is { } prNumber)
            env.Add($"REVIEW_PR_NUMBER={prNumber}");
        // session-continuation (profile's resume_session: continue): the run input names the
        // session-home run — its tree's session directory is mounted so pi reopens the
        // inherited session by id. The home tree's provisioning name travels in the input
        // (ResumeRunGuid, ADR-0009); a pre-guid home falls back to its numeric name. The
        // container user is global (RunWorkerOptions), so the home tree's chown already made
        // the directory writable for this container.
        var sessionHomeKey = scheduled.Input.ResumeRunGuid ?? scheduled.Input.ResumeRunId?.ToString();
        var sessionDirName = sessionHomeKey is { } home ? $"run-{home}" : $"run-{runKey}";

        // bind sources resolve on the HOST daemon (direct) or identically inside the VM
        // (incus — the disk devices mount the same absolute paths, ADR-0010)
        var bindsHostRoot = machinePlane.WorkspaceHostRoot.Length > 0
            ? machinePlane.WorkspaceHostRoot
            : machinePlane.WorkspaceRoot;

        try
        {
            // the workflow's VM is the substrate (ADR-0010): created on the workflow's first
            // Run, started again on every later one (resume included) — the container is
            // provisioned only once the VM reports Running. Direct mode no-ops here.
            await vmManager.EnsureRunningAsync(entry.WorkflowId, ct);
            // the provisioning client follows the substrate: the host daemon (direct) or the
            // workflow VM's daemon behind its NAT proxy (incus — endpoint from the registry)
            var docker = await provisioners.ForWorkflowAsync(entry.WorkflowId, ct);

            // the workspace bind source: the per-Run tree directory (direct — the host run
            // tree, whose /workspace RunTree.Ensure created; incus — the VM-internal ext4
            // directory ensured below, because the host share's virtiofs transport breaks
            // MSBuild's mmap and every dotnet build on the bind, ticket #86/OBS-11). The
            // host tree's own workspace dir stays empty in incus mode — provisioning parity
            // (one RunTree shape) is worth a harmless empty directory.
            var workspaceSource = $"{bindsHostRoot}/{runDirName}/{RunTree.WorkspaceDirName}";

            if (machinePlane.ProvisionMode == ProvisionMode.Incus)
            {
                // the agent talks to ITS OWN daemon (inside the VM — unsecured TCP is
                // acceptable there, the VM's single tenant is that agent itself, ADR-0010)
                var endpoint = await vmManager.GetEndpointAsync(entry.WorkflowId, ct);
                env.Add($"DOCKER_HOST={endpoint.DockerHost}");
                // the callbacks must reach the app host across the VM boundary: the app
                // host's HTTP surface is published on the bridge interface only, and the
                // bridge gateway is the VM's view of the host
                env.RemoveAll(e => e.StartsWith("PI_CALLBACK_BASE_URL="));
                env.Add($"PI_CALLBACK_BASE_URL=http://{endpoint.BridgeIp}:{machinePlane.IncusCallbackPort}");
                // the workspace lives on the VM's own ext4 (ticket #86): created owned by
                // the container user, keyed by the Run's provisioning name
                workspaceSource = await vmManager.EnsureWorkspaceAsync(entry.WorkflowId, runDirName, ct);
            }

            var plan = new ContainerPlan(
                Name: containerName,
                Image: $"{entry.Image}:{runOptions.ImageTag}",
                Env: [.. env],
                Binds:
                [
                    // the container-side targets are the Bridge group's paths (ticket #132):
                    // the runtime reads exactly these mounts, so they can never disagree
                    $"{workspaceSource}:{bridge.Workspace}",
                    $"{bindsHostRoot}/{sessionDirName}/session:{bridge.SessionDir}",
                    $"{bindsHostRoot}/{runDirName}/logs:{bridge.LogsDir}",
                    $"{bindsHostRoot}/{runDirName}/spool:{bridge.SpoolDir}",
                    // the run input (pointers v2): one file, the Bridge renders the prompt from it
                    $"{bindsHostRoot}/{runDirName}/input.json:{bridge.InputFile}:ro",
                    .. secretBinds,
                ],
                Labels: new Dictionary<string, string> { ["pi.run.id"] = runKey },
                Cpus: null,
                MemoryBytes: null,
                Network: runOptions.AgentNetwork);

            if (machinePlane.ProvisionMode == ProvisionMode.Incus)
            {
                // the VM daemon starts with no networks (compose only shapes the host daemon)
                await docker.EnsureNetworkAsync(plan.Network, ct);
                // no image pre-check here: the profile image arrives through the VM daemon's
                // registry mirror — the provisioning client pulls it explicitly on the create's
                // 404 "No such image" (the Engine API never pulls at container create —
                // observed; ticket #85's delivery decision amended by that observation).
            }
            else if (!await docker.ImageExistsAsync(plan.Image, ct))
            {
                logger.LogWarning(
                    "run {run} container {container}: profile image {image} missing — failing quietly (command {command}, input {@input})",
                    scheduled.RunId, containerName, plan.Image, scheduled.Input.Command, scheduled.Input);
                await FailProvisioningAsync(scheduled, workflowId, runId, causationId,
                    $"image missing for profile {scheduled.Input.Profile}: {plan.Image}", ct);
                return;
            }

            var created = await docker.CreateContainerAsync(plan, ct)
                ?? throw new DockerProvisioningException($"container {containerName} could not be created");
            if (!await docker.StartAndWaitRunningAsync(created,
                    TimeSpan.FromSeconds(runOptions.ContainerStartTimeoutSeconds),
                    TimeSpan.FromSeconds(runOptions.ContainerStatusPollIntervalSeconds), ct))
                throw new DockerProvisioningException($"container {containerName} did not reach running");

            await log.AppendAsync(new RunProcessing
            {
                RunId = scheduled.RunId,
                WorkflowId = scheduled.WorkflowId,
                Owner = scheduled.Input.Owner,
                Repo = scheduled.Input.Repo,
                ItemNumber = scheduled.Input.ItemNumber,
                CausationId = causationId,
            }, ct);

            await registryStore.InsertAsync(entry, created, ct);
            logger.LogInformation("run {run} started in {container}", scheduled.RunId, containerName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await log.AppendAsync(new RunFailed
            {
                RunId = scheduled.RunId,
                WorkflowId = scheduled.WorkflowId,
                Owner = scheduled.Input.Owner,
                Repo = scheduled.Input.Repo,
                ItemNumber = scheduled.Input.ItemNumber,
                Cause = $"provisioning failed: {ex.Message}",
                CausationId = causationId,
            }, ct);
            // the Run failed after EnsureRunningAsync may have started the substrate: the
            // Orchestrator can retry the Run and eventually park the Workflow, so the VM
            // must not idle through the park (ticket #98) — best-effort, the next Run
            // (or a redelivery) starts it back
            await StopVmQuietlyAsync(workflowId, runId, ct);
        }
    }

    /// <summary>Fail-closed provisioning: the Run fails before the container exists, with the cause.</summary>
    private async Task FailProvisioningAsync(RunScheduled scheduled, Guid workflowId, long runId, long causationId, string cause, CancellationToken ct)
    {
        await log.AppendAsync(new RunFailed
        {
            RunId = runId,
            WorkflowId = workflowId,
            Owner = scheduled.Input.Owner,
            Repo = scheduled.Input.Repo,
            ItemNumber = scheduled.Input.ItemNumber,
            Cause = cause,
            CausationId = causationId,
        }, ct);
        logger.LogInformation("run {run} not provisioned: {cause}", runId, cause);
        // the Workflow may already carry a VM from an earlier Run (secret validation runs
        // before EnsureRunningAsync, so nothing was started here): a parked Run must not
        // leave it idling (ticket #98) — best-effort and registry-guarded, so a fresh
        // Workflow with no VM is untouched
        await StopVmQuietlyAsync(workflowId, runId, ct);
    }

    private async Task StopRunAsync(RunStopRequested stop, long causationId, CancellationToken ct)
    {
        var runId = stop.RunId ?? throw new PermanentDeliveryException("run event without runId");
        var entry = await registryStore.GetAsync(runId, ct);
        if (entry is null)
            return; // nothing in flight

        await (await provisioners.ForWorkflowAsync(entry.WorkflowId, ct)).StopAsync(entry.ContainerName, ct);
        // container removal is disabled by owner decision: the pi-session container and its
        // logs stay on the host for diagnosability (docker logs pi-session-<runId>)
        // await docker.RemoveAsync(entry.ContainerName, ct);
        await registryStore.MarkFinishedAsync(runId, ct);
        await log.AppendAsync(new RunCancelled
        {
            RunId = runId,
            WorkflowId = entry.WorkflowId,
            Owner = entry.Input.Owner,
            Repo = entry.Input.Repo,
            ItemNumber = entry.Input.ItemNumber,
            CausationId = causationId,
        }, ct);
        logger.LogInformation("run {run} stopped on request", runId);
        // a park is a settle of the Run (ticket #98): run_stop_requested also parks workflows
        // for human input (escalation) or after exhausted provisioning retries — the VM
        // returns to its idle stopped posture, its registry row survives and /resume starts
        // the same VM back with the Docker cache intact. Destroying is the
        // workflow_vm_release_requested beat alone.
        await StopVmQuietlyAsync(entry.WorkflowId, runId, ct);
    }

    /// <summary>
    /// The Orchestrator's workflow-terminal beat (ADR-0010): destroy the released
    /// workflow's VM. A run stop request on the same stream is not this beat — it also
    /// parks workflows for human input (escalation), where the workflow continues on
    /// /resume. A release processed while a run is still unfinished waits for a
    /// redelivery: the stop request emitted just ahead of it on the stream settles the
    /// run first, and destroying under the container would pull its substrate away.
    /// </summary>
    private async Task HandleVmReleaseAsync(WorkflowVmReleaseRequested release, CancellationToken ct)
    {
        var workflowId = release.WorkflowId
            ?? throw new PermanentDeliveryException("workflow_vm_release_requested carries no workflowId");
        if (await registryStore.HasUnfinishedRunsAsync(workflowId, ct))
            return; // the in-flight run's stop settles it; a redelivered release destroys
        await DestroyVmQuietlyAsync(workflowId, release.ItemNumber, ct);
    }

    /// <summary>The destroy is hygiene after the terminal event is durably recorded: an
    /// Incus outage here must not fail the settled delivery — a leftover VM is reaped at the
    /// next startup or destroyed by the workflow's next terminal beat.</summary>
    private async Task DestroyVmQuietlyAsync(Guid workflowId, long item, CancellationToken ct)
    {
        try
        {
            await vmManager.DestroyAsync(workflowId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "item {item}: destroying the workflow's VM failed — left for the startup reap", item);
        }
    }

    private async Task HandleCallbackAsync(AgentCallback callback, long causationId, CancellationToken ct)
    {
        var runId = callback.RunId ?? throw new PermanentDeliveryException("callback carries no runId");
        var entry = await registryStore.GetAsync(runId, ct);
        if (entry is null)
        {
            // the watchdog already settled this run — expected for non-terminal callbacks, but a
            // terminal one arriving after the settle is exactly the race the watchdog must not win
            if (callback.Route is "completed" or "failed" or "cancelled")
                logger.LogWarning(
                    "run {run}: terminal {route} callback arrived after the run settled — skipped",
                    callback.RunId, callback.Route);
            return;
        }

        // instance-scoped callback guard:
        // a callback settles this run only if it names the run's own session. Anything else —
        // a mismatched or session-less body (pre-fix spool entries, foreign instances) — is not
        // ours; skip it entirely (covers every route incl. `tool`, which would otherwise post
        // events on the item stream).
        var sessionId = ParseSessionId(callback.Body);
        if (sessionId != entry.Input.SessionId)
        {
            logger.LogWarning("run {run}: callback from session {sid} skipped (current session {cur})",
                callback.RunId, sessionId ?? "<none>", entry.Input.SessionId ?? "<none>");
            return;
        }

        switch (callback.Route)
        {
            case "completed":
            {
                // the terminal payload's git facts (branch + head commit) are the Workflow's
                // pointers: the agent branch a fix round continues, the revision a review pins
                var facts = ParseGitFacts(callback.Body);
                await SettleAsync(entry, "succeeded", null, facts.Branch, facts.CommitSha, causationId, ct);
                break;
            }
            case "failed":
                await SettleAsync(entry, "failed", callback.Body ?? "bridge reported failure", null, null, causationId, ct);
                break;
            case "cancelled":
                await SettleAsync(entry, "cancelled", null, null, null, causationId, ct);
                break;
            case "tool":
                await HandleToolCallbackAsync(callback, entry, causationId, ct);
                break;
            default:
                logger.LogDebug("run {run} callback {route} recorded (no state)", callback.RunId, callback.Route);
                break;
        }
    }

    /// <summary>
    /// The route tool adapter (docs/run-worker.md): each communication tool call becomes
    /// exactly one typed event on the root item's stream. Deterministic garbage (unknown
    /// tool name, payload shape) fails the Run with the cause — the Orchestrator's
    /// auto-retry policy schedules the fresh Run; transient failures throw so the EventLog
    /// retries and eventually dead-letters. Non-communication routes stay opaque callbacks.
    /// </summary>
    private async Task HandleToolCallbackAsync(AgentCallback callback, RunEntry entry, long causationId, CancellationToken ct)
    {
        ToolCallback tool;
        try
        {
            tool = ToolEventAdapter.Parse(callback.Body);
        }
        catch (ToolCallbackException ex)
        {
            await SettleAsync(entry, "failed", ex.Message, null, null, causationId, ct);
            return;
        }

        if (ToolEventAdapter.IsSettleMarker(tool.ToolName))
        {
            // its observation settles the run via the terminal `completed` callback — no event here
            logger.LogDebug("run {run} settle marker observed (report_completion)", callback.RunId);
            return;
        }

        try
        {
            var evt = ToolEventAdapter.Translate(tool, entry, causationId);
            await log.AppendAsync(evt, ct);
            logger.LogInformation("run {run} tool {tool} → {event} on {stream}",
                callback.RunId, tool.ToolName, evt.GetType().Name, evt.StreamKey);
        }
        catch (ToolCallbackException ex)
        {
            await SettleAsync(entry, "failed", ex.Message, null, null, causationId, ct);
        }
        // anything else propagates: the EventLog's redelivery → dead-letter covers it
    }

    /// <summary>Called by the watchdog when a container exits without a terminal callback.
    /// A terminal callback that is already recorded but not yet consumed means the consumer is
    /// about to settle the run normally — failing here would race it (run 52's false RunFailed).</summary>
    internal async Task SettleOnWatchdogAsync(RunEntry entry, string cause, CancellationToken ct)
    {
        var callbacks = await reader.ReadByRunIdAsync<AgentCallback>(entry.RunId, ct);
        if (callbacks.Any(c => c.Route is "completed" or "failed" or "cancelled"))
        {
            logger.LogInformation(
                "run {run}: container exited but a terminal callback is already recorded — not failing",
                entry.RunId);
            return;
        }

        await SettleAsync(entry, "failed", cause, null, null, null, ct);
    }

    private async Task SettleAsync(RunEntry entry, string status, string? cause, string? branch, string? commitSha, long? causationId, CancellationToken ct)
    {
        await registryStore.MarkFinishedAsync(entry.RunId, ct);
        await (await provisioners.ForWorkflowAsync(entry.WorkflowId, ct)).StopAsync(entry.ContainerName, ct);
        // container removal is disabled by owner decision: the pi-session container and its
        // logs stay on the host for diagnosability (docker logs pi-session-<runId>)
        // await docker.RemoveAsync(entry.ContainerName, ct);

        IEvent terminal = status switch
        {
            "succeeded" => new RunCompleted
            {
                RunId = entry.RunId,
                WorkflowId = entry.WorkflowId,
                Owner = entry.Input.Owner,
                Repo = entry.Input.Repo,
                ItemNumber = entry.Input.ItemNumber,
                Branch = branch,
                CommitSha = commitSha,
                CausationId = causationId,
            },
            "cancelled" => new RunCancelled
            {
                RunId = entry.RunId,
                WorkflowId = entry.WorkflowId,
                Owner = entry.Input.Owner,
                Repo = entry.Input.Repo,
                ItemNumber = entry.Input.ItemNumber,
                CausationId = causationId,
            },
            _ => new RunFailed
            {
                RunId = entry.RunId,
                WorkflowId = entry.WorkflowId,
                Owner = entry.Input.Owner,
                Repo = entry.Input.Repo,
                ItemNumber = entry.Input.ItemNumber,
                Cause = cause ?? "unknown",
                CausationId = causationId,
            },
        };
        await log.AppendAsync(terminal, ct);
        logger.LogInformation("run {run} settled as {status}", entry.RunId, status);

        // the Run settled: the workflow's VM returns to its idle posture (stopped — ADR-0010's
        // per-Workflow VM lives only while its workflow works). After the terminal event, so
        // an outage can never lose the settlement — the VM just misses this stop and is
        // started by the workflow's next Run (or stopped by the next settle).
        await StopVmQuietlyAsync(entry.WorkflowId, entry.RunId, ct);
    }

    /// <summary>The settle-time VM stop (ADR-0010's "stopped when a Run settles", ticket #98):
    /// best-effort, after the terminal event is durably recorded — an Incus outage here must
    /// not fail the settled delivery; the VM just misses this stop and is started by the
    /// workflow's next Run (or stopped by the next settle).</summary>
    private async Task StopVmQuietlyAsync(Guid workflowId, long runId, CancellationToken ct)
    {
        try
        {
            await vmManager.StopAsync(workflowId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "run {run}: stopping the workflow's VM failed — left running until its next use", runId);
        }
    }

    /// <summary>
    /// The terminal completed payload's git facts — { result: { branch, commitSha } } —
    /// parsed tolerantly: an old-shaped or fact-less body settles without pointers.
    /// </summary>
    private static (string? Branch, string? CommitSha) ParseGitFacts(string? body)
    {
        if (body is null)
            return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(body);
            var result = doc.RootElement;
            if (result.TryGetProperty("result", out var nested) && nested.ValueKind == JsonValueKind.Object)
                result = nested;
            return (
                result.TryGetProperty("branch", out var branch) && branch.ValueKind == JsonValueKind.String
                    ? branch.GetString()
                    : null,
                result.TryGetProperty("commitSha", out var sha) && sha.ValueKind == JsonValueKind.String
                    ? sha.GetString()
                    : null);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// The callback body's sessionId — parsed tolerantly like the git
    /// facts; the guard treats a missing one as "not ours".
    /// </summary>
    private static string? ParseSessionId(string? body)
    {
        if (body is null)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("sessionId", out var sid)
                   && sid.ValueKind == JsonValueKind.String
                ? sid.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
