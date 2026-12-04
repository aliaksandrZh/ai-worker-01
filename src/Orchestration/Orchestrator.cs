using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Orchestration.State;

namespace PiAgent.Orchestration;

/// <summary>
/// The Orchestrator core: a pure event reactor with zero GitHub knowledge, and the
/// deterministic execution supervisor of the worker loop (ADR-0007). It admits
/// commands, keeps exactly one active Run per Workflow, owns retries, timeouts and
/// cancellation, and publishes agent-produced artifacts. It never decides the next
/// development step — that is the worker's job.
/// </summary>
public sealed class Orchestrator(
    IOrchestrationState state,
    IEventLog log,
    IEventReader eventReader,
    IOptions<OrchestrationOptions> options,
    ILogger<Orchestrator> logger)
{
    private OrchestrationOptions Options => options.Value;

    // ---- commands --------------------------------------------------------------

    public async Task HandleUserCommandAsync(UserCommand cmd, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var workflow = await state.GetOrCreateWorkflowAsync(new ItemRef(cmd.Owner, cmd.Repo, cmd.ItemNumber), uow, ct);

        if (!Permissions.AtLeast(cmd.AuthorPermission, Options.MinCommandPermission))
        {
            await RejectAsync(workflow.Id, cmd.Owner, cmd.Repo, cmd.ItemNumber,
                $"@{cmd.Author} lacks the required permission ({Options.MinCommandPermission})", uow, ct);
        }
        else switch (CommandName(cmd.Command))
        {
            case "start":
                if (workflow.Status is WorkflowStatuses.WaitingForHuman)
                {
                    await RejectAsync(workflow.Id, cmd.Owner, cmd.Repo, cmd.ItemNumber,
                        "the workflow is waiting_for_human — reply with /resume", uow, ct);
                }
                else if (await state.GetActiveRunAsync(workflow.Id, uow, ct) is { } active)
                {
                    await RejectAsync(workflow.Id, cmd.Owner, cmd.Repo, cmd.ItemNumber,
                        $"a run is {active.Status}; the workflow runs one run at a time", uow, ct);
                }
                else
                {
                    logger.LogInformation("command admitted: /start on {item} by {author}",
                        workflow.Item.Key, cmd.Author);
                    await StartRunAsync(workflow, "start", cmd.Text, resume: false, clearAwaitingUserOverlay: false, uow, ct);
                }
                break;

            case "stop":
                logger.LogInformation("command admitted: /stop on {item} by {author}",
                    workflow.Item.Key, cmd.Author);
                await StopWorkflowAsync(workflow, uow, ct);
                break;

            case "resume":
                if (workflow.Status is not WorkflowStatuses.WaitingForHuman)
                {
                    await RejectAsync(workflow.Id, cmd.Owner, cmd.Repo, cmd.ItemNumber,
                        "nothing to resume — the workflow is not waiting_for_human", uow, ct);
                }
                else if (await state.GetActiveRunAsync(workflow.Id, uow, ct) is { } parked)
                {
                    // the parked Run's stop is requested but not yet settled — resuming now
                    // would put two Runs on the Workflow at once
                    await RejectAsync(workflow.Id, cmd.Owner, cmd.Repo, cmd.ItemNumber,
                        $"the previous run is still {parked.Status} — try /resume again in a moment", uow, ct);
                }
                else
                {
                    logger.LogInformation("command admitted: /resume on {item} by {author}",
                        workflow.Item.Key, cmd.Author);
                    await StartRunAsync(workflow, "resume", cmd.Text, resume: true, clearAwaitingUserOverlay: true, uow, ct);
                }
                break;

            default:
                await RejectAsync(workflow.Id, cmd.Owner, cmd.Repo, cmd.ItemNumber,
                    $"unknown command '{cmd.Command}'", uow, ct);
                break;
        }

        await uow.Events.CommitAsync(ct);
    }

    /// <summary>
    /// Review feedback wakes an idle worker (proposal §4 wake rules): a review on the
    /// linked PR schedules a resume-like Run — the agent branch, the pinned revision and
    /// the persisted session continue — only when the Workflow is idle: `delivered` or
    /// `waiting_for_human`, with no active Run. Other statuses never wake — a Run is
    /// active under `working` (and a `cancelled`/`closed` Workflow restarts only on a
    /// fresh `/start`), so the review is ignored: feedback goes through `@bot /resume`,
    /// as the escalation comments instruct. A redelivered review cannot create a second
    /// Run: the log's (type, eventId) index drops a re-detected identical review, and a
    /// redelivered wake finds the Workflow `working`.
    /// </summary>
    public async Task HandleReviewAddedAsync(ReviewAdded evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var workflow = await state.FindWorkflowByPrNumberAsync(evt.Owner, evt.Repo, evt.PrNumber, uow, ct);

        if (workflow is null
            || workflow.Status is not (WorkflowStatuses.Delivered or WorkflowStatuses.WaitingForHuman)
            || await state.GetActiveRunAsync(workflow.Id, uow, ct) is not null)
        {
            logger.LogInformation("review {review} on {owner}/{repo}#{pr} does not wake the worker: no idle workflow",
                evt.ReviewId, evt.Owner, evt.Repo, evt.PrNumber);
        }
        else
        {
            logger.LogInformation("review {review} on {owner}/{repo}#{pr} wakes workflow {workflow}",
                evt.ReviewId, evt.Owner, evt.Repo, evt.PrNumber, workflow.Id);
            await StartRunAsync(workflow, "review", ReviewFeedback(evt), resume: true,
                clearAwaitingUserOverlay: workflow.Status is WorkflowStatuses.WaitingForHuman, uow, ct);
        }

        await uow.Events.CommitAsync(ct);
    }

    /// <summary>The wake fact a review Run reads: the review's feedback text, with the
    /// verdict standing in for a bodyless review.</summary>
    private static string ReviewFeedback(ReviewAdded evt) =>
        $"review feedback on PR {evt.PrNumber}: {(string.IsNullOrWhiteSpace(evt.Body) ? evt.Verdict : evt.Body)}";

    // ---- run lifecycle ---------------------------------------------------------

    public async Task HandleRunProcessingAsync(RunProcessing evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var runId = evt.RunId ?? throw new PermanentDeliveryException("run event without runId");

        await state.SetRunStatusAsync(runId, RunStatuses.Processing, uow, ct);

        await uow.Events.CommitAsync(ct);
    }

    public async Task HandleRunCompletedAsync(RunCompleted evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var runId = evt.RunId ?? throw new PermanentDeliveryException("run event without runId");
        var run = await state.GetRunAsync(runId, uow, ct);
        var workflow = await state.GetWorkflowAsync(run.WorkflowId, uow, ct);

        await state.SetRunStatusAsync(runId, RunStatuses.Succeeded, uow, ct);
        if (workflow.Status is not WorkflowStatuses.Working)
        {
            // parked by an escalation, cancelled, closed or already delivered — a late
            // completion does not deliver anything
            await uow.Events.CommitAsync(ct);
            return;
        }

        // the completed Run's git facts are the Workflow's pointers: the agent branch a
        // resumed Run continues and the revision a review-feedback Run pins
        await state.SetWorkflowPointersAsync(workflow.Id, evt.Branch, evt.CommitSha, uow, ct);

        if (evt.Branch is null)
        {
            // no git facts — the head branch to publish is unknown; the delivery needs a human
            await ParkForHumanAsync(workflow, runId, causationId, uow, ct);
            await NotifyAsync(workflow,
                $"run {runId} completed without git facts (branch) — cannot publish PR", uow, ct, evt);
            await uow.Events.CommitAsync(ct);
            return;
        }

        // the PR the run described: submit_pr_description's payload carries title and body;
        // the head is the branch the run actually pushed (the run_completed git facts), the
        // base comes from the same config the run input's DefaultBranch came from. The
        // workflow is delivered when the PR is actually published (PrPublished).
        var described = (await eventReader.ReadByRunIdAsync<PrDescriptionSubmitted>(runId, ct))
            .LastOrDefault();
        await log.AppendAsync(new PublishPr
        {
            Kind = PublishPrKind.Create,
            Owner = workflow.Owner,
            Repo = workflow.Repo,
            WorkflowId = workflow.Id,
            RunId = runId,
            ItemNumber = workflow.ItemNumber,
            IdempotencyKey = $"pr:{workflow.Id}:{runId}",
            HeadBranch = evt.Branch,
            BaseBranch = DefaultBranchFor(workflow.Owner, workflow.Repo),
            Title = described?.Title ?? $"AI: {run.Input.Command} on #{workflow.ItemNumber}",
            Body = described?.Body ?? $"Workflow {workflow.Id}, run {runId}",
            PrNumber = null,
        }, uow.Events, ct);

        await uow.Events.CommitAsync(ct);
    }

    public async Task HandleRunFailedAsync(RunFailed evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var runId = evt.RunId ?? throw new PermanentDeliveryException("run event without runId");
        var run = await state.GetRunAsync(runId, uow, ct);
        var workflow = await state.GetWorkflowAsync(run.WorkflowId, uow, ct);

        await state.SetRunStatusAsync(runId, RunStatuses.Failed, uow, ct);
        if (workflow.Status is not WorkflowStatuses.Working)
        {
            // parked by an escalation, cancelled, closed or delivered — the settled Run
            // changes nothing (a late failure must not resurrect a parked Workflow)
            await uow.Events.CommitAsync(ct);
            return;
        }

        var attempts = TerminalAttemptsSinceLastSuccess(workflow.Id,
            await state.ListRunsAsync(workflow.Id, uow, ct));
        if (attempts <= Options.MaxRunRetries)
        {
            // auto-retry: a new Run on the same Workflow (docs/orchestrator.md §4). The retry
            // regenerates the session id — it must not inherit (and on a reused tree, resume)
            // the failed run's pi session — and resets the continuation pointer.
            var retryInput = run.Input with { SessionId = Guid.NewGuid().ToString("N"), ResumeRunId = null };
            var newRunId = await state.CreateRunAsync(workflow.Id, retryInput, uow, ct);
            await log.AppendAsync(new RunScheduled
            {
                RunId = newRunId,
                WorkflowId = workflow.Id,
                Input = retryInput,
                Secrets = SecretsFor(retryInput.Profile),
            }, uow.Events, ct);
            logger.LogWarning("run {run} failed ({cause}); retrying as run {new} (attempt {n})",
                runId, evt.Cause, newRunId, attempts + 1);
        }
        else
        {
            await ParkForHumanAsync(workflow, runId, causationId, uow, ct);
            if (IsImageMissingCause(evt.Cause))
            {
                logger.LogWarning("workflow {workflow} parked silently after {attempts} attempts: {cause}",
                    workflow.Id, attempts, evt.Cause);
            }
            else
            {
                await NotifyAsync(workflow,
                    $"run failed after {attempts} attempts: {evt.Cause}", uow, ct, evt);
            }
        }

        await uow.Events.CommitAsync(ct);
    }

    public async Task HandleRunCancelledAsync(RunCancelled evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var runId = evt.RunId ?? throw new PermanentDeliveryException("run event without runId");

        await state.SetRunStatusAsync(runId, RunStatuses.Cancelled, uow, ct);
        await uow.Events.CommitAsync(ct);
    }

    // ---- agent tool events -----------------------------------------------------

    public async Task HandleSpecsSubmittedAsync(SpecsSubmitted evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var workflow = await state.FindWorkflowAsync(new ItemRef(evt.Owner, evt.Repo, evt.ItemNumber), uow, ct);
        if (workflow is not null && evt.RunId is { } runId
            && await state.GetRunAsync(runId, uow, ct) is { } run
            && run.WorkflowId == workflow.Id)
        {
            await log.AppendAsync(new PublishComment
            {
                Owner = evt.Owner,
                Repo = evt.Repo,
                EntityNumber = evt.ItemNumber,
                WorkflowId = workflow.Id,
                RunId = runId,
                IdempotencyKey = $"specs:{workflow.Id}:{runId}",
                Body = evt.Specs,
            }, uow.Events, ct);
        }
        await uow.Events.CommitAsync(ct);
    }

    /// <summary>
    /// report_progress (GLOSSARY "Progress report"): the Status label is set from the fixed
    /// vocabulary — the switch removes the other vocabulary labels, so the issue shows one
    /// current status — and the note, when present, is published as a short comment. The
    /// agent never invents labels: an unknown status is logged and dropped, never published.
    /// </summary>
    public async Task HandleProgressReportedAsync(ProgressReported evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var workflow = await state.FindWorkflowAsync(new ItemRef(evt.Owner, evt.Repo, evt.ItemNumber), uow, ct);
        if (workflow is not null)
        {
            if (!Options.StatusLabels.Contains(evt.Status, StringComparer.Ordinal))
            {
                logger.LogWarning("progress report on {item}: unknown status '{status}' — not published",
                    workflow.Item.Key, evt.Status);
            }
            else
            {
                foreach (var label in Options.StatusLabels)
                {
                    if (label == evt.Status) continue;
                    await LabelAsync(evt.Owner, evt.Repo, evt.ItemNumber, workflow.Id, evt.RunId,
                        $"label:{workflow.Id}:{evt.RunId}:remove:{label}", label, remove: true, uow, ct);
                }

                await LabelAsync(evt.Owner, evt.Repo, evt.ItemNumber, workflow.Id, evt.RunId,
                    $"label:{workflow.Id}:{evt.RunId}:add:{evt.Status}", evt.Status, remove: false, uow, ct);

                if (evt.Note is { } note)
                    await log.AppendAsync(new PublishComment
                    {
                        Owner = evt.Owner,
                        Repo = evt.Repo,
                        EntityNumber = evt.ItemNumber,
                        WorkflowId = workflow.Id,
                        RunId = evt.RunId,
                        IdempotencyKey = $"progress:{workflow.Id}:{evt.RunId}:{Sha256(note)}",
                        Body = note,
                    }, uow.Events, ct);
            }
        }

        await uow.Events.CommitAsync(ct);
    }

    /// <summary>
    /// Escalations park the Workflow and stop the waiting Run: clarification, decision,
    /// blocker or environment issue — the user replies with /resume (GLOSSARY "Handoff").
    /// </summary>
    public async Task HandleEscalationAsync(IEvent evt, string body, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var (item, runId) = evt switch
        {
            BlockerReported b => (new ItemRef(b.Owner, b.Repo, b.ItemNumber), b.RunId),
            ClarificationRequested c => (new ItemRef(c.Owner, c.Repo, c.ItemNumber), c.RunId),
            ReviewDecisionRequested r => (new ItemRef(r.Owner, r.Repo, r.ItemNumber), r.RunId),
            EnvIssueReported e => (new ItemRef(e.Owner, e.Repo, e.ItemNumber), e.RunId),
            _ => throw new InvalidOperationException($"not an escalation: {evt.GetType().Name}"),
        };

        var workflow = await state.FindWorkflowAsync(item, uow, ct);
        if (workflow is not null)
        {
            await ParkForHumanAsync(workflow, runId, causationId, uow, ct);

            if (runId is > 0)
                await RequestStopAsync(runId.Value, workflow, uow, ct);

            await NotifyAsync(workflow, body, uow, ct, evt as RootEvent);
        }

        await uow.Events.CommitAsync(ct);
    }

    /// <summary>
    /// report_pr_creation (the direct-publication PR signal, docs name `pr_reported`):
    /// the worker reports a PR it created itself. The Orchestrator validates the URL
    /// structurally — it must parse to the same owner/repo as the Workflow — and records
    /// the PR number as the Workflow's head PR, the same storage PrPublished feeds (the
    /// pointer the Review wake and review-revision pinning consume). No status, delivery
    /// or publication change; the old submit_pr_description path keeps publishing. A URL
    /// that does not match the Workflow's repository is logged and dropped, never recorded.
    /// </summary>
    public async Task HandlePrCreationReportedAsync(PrCreationReported evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var workflow = await state.FindWorkflowAsync(new ItemRef(evt.Owner, evt.Repo, evt.ItemNumber), uow, ct);
        if (workflow is not null
            && (evt.RunId is not { } runId
                || await state.GetRunAsync(runId, uow, ct) is { } run && run.WorkflowId == workflow.Id))
        {
            if (!TryParsePrUrl(evt.PrUrl, out var owner, out var repo, out var prNumber)
                || !owner.Equals(workflow.Owner, StringComparison.OrdinalIgnoreCase)
                || !repo.Equals(workflow.Repo, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("pr report on {item}: url does not point at {owner}/{repo} — not recorded",
                    workflow.Item.Key, workflow.Owner, workflow.Repo);
            }
            else
            {
                await state.SetWorkflowHeadPrNumberAsync(workflow.Id, prNumber, uow, ct);
            }
        }

        await uow.Events.CommitAsync(ct);
    }

    /// <summary>
    /// Structural URL validation (docs: the Orchestrator keeps zero GitHub knowledge — it
    /// parses, it never reads): a GitHub pull-request URL of the form
    /// https://github.com/&lt;owner&gt;/&lt;repo&gt;/pull/&lt;number&gt;, optionally with
    /// trailing path segments (files, commits). No other host or shape parses.
    /// </summary>
    internal static bool TryParsePrUrl(string? prUrl, out string owner, out string repo, out long prNumber)
    {
        owner = repo = "";
        prNumber = 0;
        if (string.IsNullOrWhiteSpace(prUrl) || !Uri.TryCreate(prUrl.Trim(), UriKind.Absolute, out var uri))
            return false;
        if (uri.Host is not ("github.com" or "www.github.com"))
            return false;

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4
            || !segments[2].Equals("pull", StringComparison.OrdinalIgnoreCase)
            || !long.TryParse(segments[3], out prNumber) || prNumber <= 0)
            return false;

        owner = segments[0];
        repo = segments[1];
        return true;
    }

    // ---- lifecycle beats -------------------------------------------------------

    /// <summary>Issue closure closes the Workflow and stops the active Run — nothing is woken.</summary>
    public async Task HandleItemClosedAsync(ItemClosed evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var workflow = await state.FindWorkflowAsync(new ItemRef(evt.Owner, evt.Repo, evt.Number), uow, ct);
        if (workflow is not null)
        {
            await state.SetWorkflowStatusAsync(workflow.Id, WorkflowStatuses.Closed, uow, ct);
            await StopInFlightRunsAsync(workflow, uow, ct);
        }

        await uow.Events.CommitAsync(ct);
    }

    /// <summary>
    /// The Publisher's PR create succeeded — the loop delivered: the workflow becomes
    /// delivered and records the real PR number (resumed runs and review feedback post to
    /// it). No workflow (PR published for an unknown item) — a replayed or foreign
    /// PrPublished: a no-op.
    /// </summary>
    public async Task HandlePrPublishedAsync(PrPublished evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var workflow = await state.FindWorkflowAsync(new ItemRef(evt.Owner, evt.Repo, evt.ItemNumber), uow, ct);
        if (workflow is not null)
        {
            await state.SetWorkflowHeadPrNumberAsync(workflow.Id, evt.PrNumber, uow, ct);
            if (workflow.Status is WorkflowStatuses.Working)
                await state.SetWorkflowStatusAsync(workflow.Id, WorkflowStatuses.Delivered, uow, ct);
        }

        await uow.Events.CommitAsync(ct);
    }

    /// <summary>
    /// A PR publication died permanently (PublishFailed, announced by the Publisher
    /// before dead-lettering): the Workflow waiting on that PR parks for a human —
    /// processing must never be a terminal state. A fresh command (or /resume) restarts.
    /// </summary>
    public async Task HandlePublishFailedAsync(PublishFailed evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var workflow = await state.FindWorkflowAsync(new ItemRef(evt.Owner, evt.Repo, evt.ItemNumber), uow, ct);
        if (workflow is not null && workflow.Status is WorkflowStatuses.Working or WorkflowStatuses.Delivered)
        {
            await ParkForHumanAsync(workflow, null, causationId, uow, ct);
            await NotifyAsync(workflow,
                $"PR publication failed permanently: {evt.Cause} — the workflow needs a human", uow, ct, evt);
        }

        await uow.Events.CommitAsync(ct);
    }

    /// <summary>
    /// New commits on the PR pin the revision a review-feedback Run reviews: the head sha
    /// becomes the Workflow's review pin (the review head pin, GLOSSARY "Workflow status").
    /// Pushes themselves never wake the worker — they are the worker's own doing.
    /// </summary>
    public async Task HandlePrUpdatedAsync(PrUpdated evt, long causationId, CancellationToken ct)
    {
        await using var uow = await state.Factory.BeginAsync(causationId, ct);
        var workflow = await state.FindWorkflowByPrNumberAsync(evt.Owner, evt.Repo, evt.PrNumber, uow, ct);
        if (workflow is not null)
            await state.SetWorkflowPointersAsync(workflow.Id, agentBranch: null, headSha: evt.HeadSha, uow, ct);

        await uow.Events.CommitAsync(ct);
    }

    // ---- internals ---------------------------------------------------------------

    /// <summary>The command surface: exactly start, stop, resume (ADR-0007, GLOSSARY "Command").</summary>
    private static string? CommandName(string command)
    {
        var name = command.Trim().ToLowerInvariant();
        if (name.StartsWith('/')) name = name[1..];
        return name is "start" or "stop" or "resume" ? name : null;
    }

    /// <summary>
    /// Schedules one Run on the Workflow. Commands and the review wake are the admission
    /// points (the one-active-run rule is enforced at admission); retries and resumes
    /// schedule because the previous Run settled or is parked. `clearAwaitingUserOverlay`
    /// releases the awaiting-user overlay label — on a /resume reply, or a review wake
    /// arriving while the Workflow is waiting_for_human.
    /// </summary>
    private async Task StartRunAsync(WorkflowRow workflow, string command, string? text, bool resume, bool clearAwaitingUserOverlay, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        await state.SetWorkflowStatusAsync(workflow.Id, WorkflowStatuses.Working, uow, ct);

        var input = new RunInput
        {
            Owner = workflow.Owner,
            Repo = workflow.Repo,
            ItemNumber = workflow.ItemNumber,
            PrNumber = workflow.HeadPrNumber,
            // the command text is the run's wake fact: the trailing context the user wrote
            // after the directive (a /resume reply reaches the worker verbatim)
            Command = string.IsNullOrWhiteSpace(text) ? command : text,
            Profile = Options.WorkerProfile,
            AgentBranch = resume ? workflow.AgentBranch : null,
            DefaultBranch = DefaultBranchFor(workflow.Owner, workflow.Repo),
            ReviewHeadSha = resume ? workflow.HeadSha : null,
        };
        // the globally unique pi session id (docs/run-session-id.md): generated here, persisted
        // on the run row and the run_scheduled event — they must agree. A session-continuation
        // resume inherits the previous run's id instead (and names it via ResumeRunId); a
        // previous run without a session id (legacy row) falls back to a fresh id.
        long? resumeRunId = resume && ContinuesPreviousSession(input.Profile)
            ? (await state.GetLatestRunAsync(workflow.Id, uow, ct))?.Id
            : null;
        if (resumeRunId is { } prevRunId
            && await state.GetRunAsync(prevRunId, uow, ct) is { } prev
            && prev.Input.SessionId is { } inherited)
        {
            // the anchor is the SESSION HOME — the run whose tree holds the session file (the
            // first run of the continuation chain); later hops inherit it, the mount stays fixed
            input = input with { SessionId = inherited, ResumeRunId = prev.Input.ResumeRunId ?? prevRunId };
        }
        else
        {
            input = input with { SessionId = Guid.NewGuid().ToString("N") };
        }

        var runId = await state.CreateRunAsync(workflow.Id, input, uow, ct);
        await log.AppendAsync(new RunScheduled
        {
            RunId = runId,
            WorkflowId = workflow.Id,
            Input = input,
            Secrets = SecretsFor(input.Profile),
        }, uow.Events, ct);

        if (clearAwaitingUserOverlay)
        {
            // the release from waiting_for_human removes the awaiting-user overlay: the
            // status label the handoff overlaid shows again (T2)
            await LabelAsync(workflow.Owner, workflow.Repo, workflow.ItemNumber, workflow.Id, runId,
                $"label:{workflow.Id}:{runId}:remove:{Options.AwaitingUserLabel}",
                Options.AwaitingUserLabel, remove: true, uow, ct);
        }
    }

    /// <summary>The profile's secret NAMES (config plane profile_secrets) for run_scheduled.</summary>
    private IReadOnlyList<string> SecretsFor(string profile) =>
        Options.ProfileSecrets.TryGetValue(profile, out var names)
            ? names
            : [];

    private string DefaultBranchFor(string owner, string repo) =>
        Options.DefaultBranches.TryGetValue($"{owner}/{repo}", out var branch)
            ? branch
            : Options.DefaultBranchFallback;

    private bool ContinuesPreviousSession(string profile) =>
        Options.ProfileResumeSession.TryGetValue(profile, out var cont) && cont;

    /// <summary>
    /// Failed-run attempts per Workflow: the terminal runs (failed + cancelled) after the
    /// most recent succeeded run — a fresh admission (a new round) resets the budget.
    /// </summary>
    private static int TerminalAttemptsSinceLastSuccess(long workflowId, IReadOnlyList<RunRow> runs)
    {
        var lastSuccess = -1;
        for (var i = runs.Count - 1; i >= 0; i--)
        {
            if (runs[i].Status is RunStatuses.Succeeded)
            {
                lastSuccess = i;
                break;
            }
        }

        var attempts = 0;
        for (var i = lastSuccess + 1; i < runs.Count; i++)
        {
            if (runs[i].Status is RunStatuses.Failed or RunStatuses.Cancelled)
                attempts++;
        }
        return attempts;
    }

    /// <summary>
    /// Parking for a human (GLOSSARY "Waiting for Human"): the Workflow status plus the
    /// awaiting-user overlay label, which stays until /resume removes it (T2). The overlay
    /// add is keyed on the causationId — the identity of the triggering event occurrence —
    /// so a redelivered trigger cannot re-publish, while every distinct park (a re-park
    /// after a resume) applies the overlay again.
    /// </summary>
    private async Task ParkForHumanAsync(WorkflowRow workflow, long? runId, long causationId, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        await state.SetWorkflowStatusAsync(workflow.Id, WorkflowStatuses.WaitingForHuman, uow, ct);
        await LabelAsync(workflow.Owner, workflow.Repo, workflow.ItemNumber, workflow.Id, runId,
            $"label:{workflow.Id}:park:{causationId}:add:{Options.AwaitingUserLabel}",
            Options.AwaitingUserLabel, remove: false, uow, ct);
    }

    /// <summary>One Status label write on the root item's stream (T2); the Publisher's
    /// key-once guard deduplicates the GitHub mutation under redelivery.</summary>
    private Task LabelAsync(string owner, string repo, long itemNumber, long workflowId, long? runId,
        string idempotencyKey, string label, bool remove, IOrchestrationUnitOfWork uow, CancellationToken ct) =>
        log.AppendAsync(new PublishLabel
        {
            Owner = owner,
            Repo = repo,
            EntityNumber = itemNumber,
            WorkflowId = workflowId,
            RunId = runId,
            IdempotencyKey = idempotencyKey,
            Label = label,
            Remove = remove,
        }, uow.Events, ct);

    private async Task StopWorkflowAsync(WorkflowRow workflow, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        await state.SetWorkflowStatusAsync(workflow.Id, WorkflowStatuses.Cancelled, uow, ct);
        await StopInFlightRunsAsync(workflow, uow, ct);
    }

    private async Task StopInFlightRunsAsync(WorkflowRow workflow, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        foreach (var run in await state.ListRunsAsync(workflow.Id, uow, ct))
        {
            if (run.Status is RunStatuses.Scheduled or RunStatuses.Processing)
                await RequestStopAsync(run.Id, workflow, uow, ct);
        }
    }

    private async Task RequestStopAsync(long runId, WorkflowRow workflow, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        await log.AppendAsync(new RunStopRequested
        {
            RunId = runId,
            Owner = workflow.Owner,
            Repo = workflow.Repo,
            ItemNumber = workflow.ItemNumber,
            WorkflowId = workflow.Id,
            Reason = "cancelled",
        }, uow.Events, ct);
    }

    /// <summary>
    /// The RunWorker's quiet-early-exit cause ("image missing for profile X: image"): the run
    /// failed before provisioning, deterministically, and a GitHub comment would only feed the
    /// poller's resume loop (docs/incident-2026-11-26-follow-ups.md Block 2.2.1).
    /// </summary>
    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool IsImageMissingCause(string? cause) =>
        cause is not null && cause.StartsWith("image missing", StringComparison.Ordinal);

    private Task NotifyAsync(WorkflowRow workflow, string body, IOrchestrationUnitOfWork uow, CancellationToken ct, RootEvent? sourceEvent = null) =>
        log.AppendAsync(new PublishComment
        {
            Owner = workflow.Owner,
            Repo = workflow.Repo,
            EntityNumber = workflow.ItemNumber,
            WorkflowId = workflow.Id,
            RunId = sourceEvent?.RunId,
            // the body is free text and can exceed the b-tree index limit (2704 bytes),
            // which would fail the marker insert and replay the publish on every retry
            IdempotencyKey = $"notification:{workflow.Id}:{Sha256(body)}",
            Body = body,
        }, uow.Events, ct);

    private async Task RejectAsync(long workflowId, string owner, string repo, long itemNumber, string reason, IOrchestrationUnitOfWork uow, CancellationToken ct)
    {
        logger.LogInformation("command rejected on {owner}/{repo}#{number}: {reason}", owner, repo, itemNumber, reason);
        await log.AppendAsync(new PublishComment
        {
            Owner = owner,
            Repo = repo,
            EntityNumber = itemNumber,
            WorkflowId = workflowId,
            IdempotencyKey = $"rejected:{owner}/{repo}#{itemNumber}:{Sha256(reason)}",
            Body = $"command rejected: {reason}",
        }, uow.Events, ct);
    }
}
