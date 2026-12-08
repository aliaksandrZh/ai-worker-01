using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PiAgent.Events;
using PiAgent.Events.Postgres;
using PiAgent.Orchestration;
using PiAgent.Orchestration.State;
using PiAgent.Orchestration.State.Postgres;
using PiAgent.Tests.Postgres;
using Xunit;


namespace PiAgent.Events.Tests;

/// <summary>
/// The Orchestrator reactor against the real Postgres state + log: admission, the
/// Workflow/Run machine, retries, escalation parking, cancellation and closure
/// (docs/orchestrator.md, ADR-0007).
/// </summary>
[Collection("PostgresLog")]
public sealed class OrchestratorReactorTests : IAsyncLifetime
{
    private readonly PostgresFixture _fx;
    private readonly EventQueueStore _log;
    private readonly PostgresOrchestrationState _state;
    private readonly Orchestrator _orchestrator;

    public OrchestratorReactorTests(PostgresFixture fx)
    {
        _fx = fx;
        _log = fx.Log;
        _state = new PostgresOrchestrationState(
            fx.DataSource, fx.Log);
        _orchestrator = new Orchestrator(
            _state, _log, _log, _log, Options.Create(TestOptions()),
            NullLogger<Orchestrator>.Instance);
    }

    public async Task InitializeAsync()
    {
        await _fx.ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // reads go through a real unit of work; the handlers have already committed,
    // so an uncommitted (rolled-back) read transaction sees everything

    // the Orchestrator Settings group's DTO carries no defaults (ADR-0011): the reactor
    // tests pin the fixture settings.json's values here and override per test
    private static OrchestrationOptions TestOptions(Action<OrchestrationOptions>? configure = null)
    {
        // the fixture settings.json's values, pinned here (the DTO carries no defaults)
        var options = new OrchestrationOptions
        {
            MinCommandPermission = "write",
            WorkerProfile = "azh-worker",
            MaxRunRetries = 2,
            DefaultBranches = new Dictionary<string, string>(),
            DefaultBranchFallback = "main",
            ProfileSecrets = new Dictionary<string, IReadOnlyList<string>>(),
            StatusLabels = ["grilling", "writing-spec", "implementing", "verifying", "delivered"],
            AwaitingUserLabel = "awaiting-user",
            ProfileResumeSession = new Dictionary<string, bool> { ["azh-worker"] = true },
        };
        configure?.Invoke(options);
        return options;
    }

    private async Task<WorkflowRow> WorkflowAsync(Guid workflowId)
    {
        await using var uow = await _state.Factory.BeginAsync(null, CancellationToken.None);
        return await _state.GetWorkflowAsync(workflowId, uow, CancellationToken.None);
    }

    private async Task<RunRow> RunAsync(long runId)
    {
        await using var uow = await _state.Factory.BeginAsync(null, CancellationToken.None);
        return await _state.GetRunAsync(runId, uow, CancellationToken.None);
    }

    private async Task<RunRow?> ActiveRunAsync(Guid workflowId)
    {
        await using var uow = await _state.Factory.BeginAsync(null, CancellationToken.None);
        return await _state.GetActiveRunAsync(workflowId, uow, CancellationToken.None);
    }

    private async Task<WorkflowRow?> FindWorkflowScopedAsync(ItemRef item)
    {
        await using var uow = await _state.Factory.BeginAsync(null, CancellationToken.None);
        return await _state.FindWorkflowAsync(item, uow, CancellationToken.None);
    }

    private async Task<IReadOnlyList<IEvent>> AppendedAsync() => await _fx.AppendedAsync();

    private static UserCommand Command(string command = "/start", string permission = "write", string? text = null) =>
        new UserCommand { Command = command, Owner = "o", Repo = "r", ItemNumber = 1,
            CommentId = 100, Author = "u", AuthorPermission = permission, Text = text };

    private async Task<WorkflowRow> RunCommandAsync(UserCommand cmd)
    {
        await _orchestrator.HandleUserCommandAsync(cmd, 0, CancellationToken.None);
        var workflow = await FindWorkflowScopedAsync(new ItemRef(cmd.Owner, cmd.Repo, cmd.ItemNumber));
        return workflow ?? throw new InvalidOperationException("workflow missing");
    }

    [Fact]
    public async Task Start_admits_to_a_working_workflow_and_a_scheduled_run()
    {
        var workflow = await RunCommandAsync(Command());

        Assert.Equal(WorkflowStatuses.Working, workflow.Status);
        var active = await ActiveRunAsync(workflow.Id);
        Assert.Equal(RunStatuses.Scheduled, Assert.IsType<RunRow>(active).Status);
        Assert.Contains(await AppendedAsync(), e => e is RunScheduled s && s.Input.Profile == "azh-worker");
    }

    [Fact]
    public async Task Start_with_trailing_text_carries_the_text_as_the_run_command()
    {
        await RunCommandAsync(Command(text: "build the thing"));

        var scheduled = Assert.Single((await AppendedAsync()).OfType<RunScheduled>());
        Assert.Equal("build the thing", scheduled.Input.Command);
    }

    [Fact]
    public async Task Scheduled_input_carries_the_v2_pointers()
    {
        await RunCommandAsync(Command());

        var scheduled = Assert.Single((await AppendedAsync()).OfType<RunScheduled>());
        Assert.Null(scheduled.Input.AgentBranch); // a fresh round clones plain
        Assert.Null(scheduled.Input.ReviewHeadSha);
        Assert.Null(scheduled.Input.PrNumber);
        Assert.Equal("main", scheduled.Input.DefaultBranch); // fallback: no registry entry
    }

    // the wiring fills Options.DefaultBranches from the repository registry in Postgres
    // (ADR-0011); the reactor resolves the per-repo branch from the options map
    [Fact]
    public async Task Default_branch_comes_from_the_repository_registry()
    {
        var orchestrator = new Orchestrator(_state, _log, _log, _log,
            Options.Create(TestOptions(o => o.DefaultBranches = new Dictionary<string, string> { ["o/r"] = "develop" })),
            NullLogger<Orchestrator>.Instance);
        await orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);

        var scheduled = Assert.Single((await AppendedAsync()).OfType<RunScheduled>());
        Assert.Equal("develop", scheduled.Input.DefaultBranch);
    }

    [Fact]
    public async Task A_second_start_while_a_run_is_active_is_rejected()
    {
        await RunCommandAsync(Command());
        await _orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);

        Assert.Contains(await AppendedAsync(), e =>
            e is PublishComment { Body: var b } && b.Contains("one run at a time"));
        Assert.Single((await AppendedAsync()).OfType<RunScheduled>());
    }

    [Fact]
    public async Task A_start_on_a_waiting_for_human_workflow_is_rejected()
    {
        var workflow = await RunCommandAsync(Command());
        await EscalateAsync(workflow.Id, 1);

        await _orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);

        Assert.Contains(await AppendedAsync(), e =>
            e is PublishComment { Body: var b } && b.Contains("waiting_for_human"));
        Assert.Single((await AppendedAsync()).OfType<RunScheduled>());
    }

    [Fact]
    public async Task Low_permission_author_is_rejected()
    {
        await RunCommandAsync(Command(permission: "read"));

        Assert.Contains(await AppendedAsync(), e =>
            e is PublishComment { Body: var b } && b.Contains("permission"));
        Assert.DoesNotContain(await AppendedAsync(), e => e is RunScheduled);
    }

    [Fact]
    public async Task Run_completed_with_a_reported_pr_records_the_head_pr_and_delivers()
    {
        var workflow = await RunCommandAsync(Command());
        // the agent created the PR itself and reported it: the run's pr_reported event is
        // the delivery fact — run completion records the head PR (the reported-PR consumer
        // may race ahead, so the flip and the recorded PR are one atomic fact) and delivers
        await _log.AppendAsync(new PrCreationReported
        {
            Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, PrUrl = "https://github.com/o/r/pull/33",
        }, CancellationToken.None);
        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = "ai/task-1", CommitSha = "c0ffee" }, 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Delivered, workflow.Status);
        Assert.Equal("ai/task-1", workflow.AgentBranch);
        Assert.Equal("c0ffee", workflow.HeadSha);
        Assert.Equal(33, workflow.HeadPrNumber); // the reported PR is the one reviews arrive on

        // the flip is state only: no publication intent rides the delivery — the agent
        // published the PR itself
        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishLabel or PublishComment);
    }

    [Fact]
    public async Task Run_completed_with_git_facts_but_no_reported_pr_parks_with_a_notification()
    {
        var workflow = await RunCommandAsync(Command());

        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = "ai/task-1", CommitSha = "c0ffee" }, 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, workflow.Status);
        Assert.Equal("ai/task-1", workflow.AgentBranch); // the git facts are still recorded
        Assert.Null(workflow.HeadPrNumber);
        Assert.Contains(await AppendedAsync(), e =>
            e is PublishComment
            {
                Body: var b, IdempotencyKey: var key, WorkflowId: var w, RunId: var r,
            } && b.Contains("no reported PR")
                && key.StartsWith("notification:", StringComparison.Ordinal)
                && w == workflow.Id && r == 1); // the notification keeps its idempotency-key treatment
    }

    [Fact]
    public async Task Run_completed_without_git_facts_parks_the_workflow_and_notifies()
    {
        var workflow = await RunCommandAsync(Command());

        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = null, CommitSha = null }, 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, workflow.Status);
        Assert.Contains(await AppendedAsync(), e =>
            e is PublishComment
            {
                Body: var b, IdempotencyKey: var key,
            } && b.Contains("without git facts")
                && key.StartsWith("notification:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pr_creation_reported_records_the_head_pr_without_status_or_publication_change()
    {
        var workflow = await RunCommandAsync(Command());

        await _orchestrator.HandlePrCreationReportedAsync(
            new PrCreationReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, PrUrl = "https://github.com/o/r/pull/33" },
            0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(33, workflow.HeadPrNumber); // run completion re-records the same fact
        Assert.Equal(WorkflowStatuses.Working, workflow.Status); // delivered only at run completion
        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishComment or PublishLabel);
        Assert.Single((await AppendedAsync()).OfType<RunScheduled>()); // no run chained
    }

    [Fact]
    public async Task A_pr_report_url_not_pointing_at_the_workflow_is_not_recorded()
    {
        var workflow = await RunCommandAsync(Command());

        foreach (var prUrl in new[]
                 {
                     "https://github.com/other/repo/pull/33",
                     "https://gitlab.com/o/r/pull/33",
                     "https://github.com/o/r/issues/33",
                     "not a url at all",
                 })
        {
            await _orchestrator.HandlePrCreationReportedAsync(
                new PrCreationReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, PrUrl = prUrl },
                0, CancellationToken.None);
        }

        Assert.Null((await WorkflowAsync(workflow.Id)).HeadPrNumber);
        Assert.Equal(WorkflowStatuses.Working, (await WorkflowAsync(workflow.Id)).Status);
        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishComment or PublishLabel);
    }

    [Fact]
    public async Task Run_failure_retries_then_parks_with_notification()
    {
        var workflow = await RunCommandAsync(Command());

        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = "boom" }, 0, CancellationToken.None);
        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 2, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = "boom" }, 0, CancellationToken.None);

        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 3, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = "boom" }, 0, CancellationToken.None);
        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, workflow.Status);
        Assert.Contains(await AppendedAsync(), e =>
            e is PublishComment
            {
                Body: var b, WorkflowId: var workflowId, RunId: var runId,
            } && b.Contains("failed")
                && workflowId == workflow.Id && runId == 3);
        Assert.Equal(3, (await AppendedAsync()).OfType<RunScheduled>().Count()); // two retries
    }

    [Fact]
    public async Task A_fresh_workflows_id_is_a_guid_its_first_run_carries_it()
    {
        // the Workflow's identity IS a GUID (ADR-0010): the Orchestrator generates it at
        // workflow creation; the run_scheduled event carries it in its WorkflowId
        // correlation column — the Run Worker's existing read path, no new one
        var workflow = await RunCommandAsync(Command());

        Assert.NotEqual(Guid.Empty, workflow.Id);
        var scheduled = Assert.Single((await AppendedAsync()).OfType<RunScheduled>());
        Assert.Equal(workflow.Id, scheduled.WorkflowId);
    }

    [Fact]
    public async Task A_retry_starts_a_fresh_session()
    {
        var workflow = await RunCommandAsync(Command());
        var first = Assert.Single((await AppendedAsync()).OfType<RunScheduled>());

        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = first.RunId!.Value, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = "boom" }, 0, CancellationToken.None);

        var retry = (await AppendedAsync()).OfType<RunScheduled>().Last();
        Assert.NotEqual(first.Input.SessionId, retry.Input.SessionId);
        Assert.Null(retry.Input.ResumeRunId);
        // the Run GUID rotates with the run row too (ADR-0009): the retry's tree, container
        // and spool identity must never be the failed run's
        Assert.NotEqual(first.Input.RunGuid, retry.Input.RunGuid);
        Assert.Null(retry.Input.ResumeRunGuid);
        // the retry is a new Run row on the SAME Workflow: the Run GUID rotates, the
        // Workflow's GUID identity must not (ADR-0010)
        Assert.Equal(first.WorkflowId, retry.WorkflowId);
    }

    [Fact]
    public async Task Image_missing_failures_retry_silently_then_park_without_a_notification()
    {
        var workflow = await RunCommandAsync(Command());
        var cause = "image missing for profile coder: agent-coder:latest";

        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = cause }, 0, CancellationToken.None);
        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 2, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = cause }, 0, CancellationToken.None);

        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 3, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = cause }, 0, CancellationToken.None);
        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, workflow.Status);
        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishComment);
    }

    [Fact]
    public async Task A_silently_parked_workflow_resumes_via_the_resume_command()
    {
        var workflow = await RunCommandAsync(Command());
        var cause = "image missing for profile coder: agent-coder:latest";
        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = cause }, 0, CancellationToken.None);
        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 2, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = cause }, 0, CancellationToken.None);
        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 3, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = cause }, 0, CancellationToken.None);
        var runsBefore = (await AppendedAsync()).OfType<RunScheduled>().Count();

        await _orchestrator.HandleUserCommandAsync(Command("/resume"), 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Working, workflow.Status);
        Assert.Equal(runsBefore + 1, (await AppendedAsync()).OfType<RunScheduled>().Count());
    }

    [Fact]
    public async Task Stop_cancels_the_workflow_and_stops_its_runs()
    {
        var workflow = await RunCommandAsync(Command());
        // the in-flight shape (the queued-run stop is the cancel-pending path, its own test):
        // the worker claimed the run — the stop request settles it
        await _orchestrator.HandleRunProcessingAsync(
            new RunProcessing { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1 }, 0, CancellationToken.None);
        await _orchestrator.HandleUserCommandAsync(Command("/stop"), 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Cancelled, workflow.Status);
        Assert.Contains(await AppendedAsync(), e => e is RunStopRequested);
        // the workflow-terminal VM beat (ADR-0010): the release follows the stop request
        var release = Assert.Single(await AppendedAsync(), e => e is WorkflowVmReleaseRequested) as WorkflowVmReleaseRequested;
        Assert.Equal(workflow.Id, release!.WorkflowId);
        Assert.Equal("cancelled", release.Reason);
    }

    [Fact]
    public async Task Stop_of_a_queued_run_cancels_the_pending_delivery_without_a_stop_request()
    {
        // the VM capacity limit's cancellation path (ADR-0010 amendment #106): the Run is
        // scheduled but never claimed — its run_scheduled may sit deferred on the stream,
        // where it blocks a stop event behind itself. The Orchestrator cancels the pending
        // delivery and the run row atomically; no RunStopRequested is appended (the run
        // never delivers — the RunWorker would no-op on it anyway).
        var workflow = await RunCommandAsync(Command());
        var runId = (await ActiveRunAsync(workflow.Id))!.Id;
        Assert.Equal(RunStatuses.Scheduled, (await RunAsync(runId)).Status);

        await _orchestrator.HandleUserCommandAsync(Command("/stop"), 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Cancelled, workflow.Status);
        Assert.Equal(RunStatuses.Cancelled, (await RunAsync(runId)).Status);
        Assert.DoesNotContain(await AppendedAsync(), e => e is RunStopRequested);
        // the pending delivery is gone — a consumer will never claim it
        // the pending delivery is gone — a consumer will never claim it
        Assert.Empty(await _log.ClaimAsync([EventRegistry.TypeName(typeof(RunScheduled))], 10, TimeSpan.FromMinutes(5), CancellationToken.None));
        // the workflow-terminal VM beat still fires: an idle workflow's release destroys its VM
        Assert.Contains(await AppendedAsync(), e => e is WorkflowVmReleaseRequested);
    }

    [Fact]
    public async Task Stop_of_an_in_flight_run_still_appends_the_stop_request()
    {
        // the claimed Run (run_processing consumed → Processing): the delivery is live —
        // the stop request path is unchanged, the cancel-pending must not fire
        var workflow = await RunCommandAsync(Command());
        var runId = (await ActiveRunAsync(workflow.Id))!.Id;
        await _orchestrator.HandleRunProcessingAsync(
            new RunProcessing { RunId = runId, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1 }, 0, CancellationToken.None);
        Assert.Equal(RunStatuses.Processing, (await RunAsync(runId)).Status);

        await _orchestrator.HandleUserCommandAsync(Command("/stop"), 0, CancellationToken.None);

        var stop = Assert.Single(await AppendedAsync(), e => e is RunStopRequested) as RunStopRequested;
        Assert.Equal(runId, stop!.RunId);
    }

    // ---- progress reports → status labels (T2) --------------------------------------

    [Fact]
    public async Task A_progress_report_sets_the_status_label_and_nothing_else()
    {
        var workflow = await RunCommandAsync(Command());

        await _orchestrator.HandleProgressReportedAsync(
            new ProgressReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, Status = "implementing" },
            0, CancellationToken.None);

        var labels = (await AppendedAsync()).OfType<PublishLabel>().ToList();
        Assert.Contains(labels, l => l is { Remove: false, Label: "implementing" });
        Assert.Equal(workflow.Id, labels.Single(l => l.Label == "implementing").WorkflowId);
        Assert.Equal(1, labels.Single(l => l.Label == "implementing").RunId);
        // the label is the whole visible contract: no comment is relayed (T4 — the agent
        // authors its own content via gh)
        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishComment);
    }

    [Fact]
    public async Task A_progress_report_replaces_the_previous_status_label()
    {
        await RunCommandAsync(Command());

        await _orchestrator.HandleProgressReportedAsync(
            new ProgressReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, Status = "implementing" },
            0, CancellationToken.None);

        // the fixed vocabulary carries one current status label: the switch removes the others
        var removed = (await AppendedAsync()).OfType<PublishLabel>().Where(l => l.Remove).Select(l => l.Label).ToList();
        Assert.Equal(["grilling", "writing-spec", "verifying", "delivered"], removed);
        Assert.Single((await AppendedAsync()).OfType<PublishLabel>(), l => l is { Remove: false, Label: "implementing" });
        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishComment); // status only — no comment
    }

    [Fact]
    public async Task An_unknown_status_is_logged_and_never_published()
    {
        await RunCommandAsync(Command());
        var labelsBefore = (await AppendedAsync()).OfType<PublishLabel>().Count();

        await _orchestrator.HandleProgressReportedAsync(
            new ProgressReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, Status = "frobnicating" },
            0, CancellationToken.None);

        // the agent never invents labels: the whole report is dropped
        Assert.Equal(labelsBefore, (await AppendedAsync()).OfType<PublishLabel>().Count());
        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishComment);
    }

    [Fact]
    public async Task An_escalation_applies_the_awaiting_user_overlay()
    {
        var workflow = await RunCommandAsync(Command());

        await EscalateAsync(workflow.Id, 1);

        Assert.Contains(await AppendedAsync(), e =>
            e is PublishLabel { Remove: false, Label: "awaiting-user", WorkflowId: var w } && w == workflow.Id);
    }

    [Fact]
    public async Task A_resume_removes_the_awaiting_user_overlay()
    {
        var workflow = await RunCommandAsync(Command());
        await EscalateAsync(workflow.Id, 1);
        await SettleParkedRunAsync(1);

        await _orchestrator.HandleUserCommandAsync(Command("/resume", text: "the answer"), 0, CancellationToken.None);

        Assert.Contains(await AppendedAsync(), e =>
            e is PublishLabel { Remove: true, Label: "awaiting-user", WorkflowId: var w } && w == workflow.Id);
    }

    [Fact]
    public async Task A_terminal_failure_park_applies_the_awaiting_user_overlay()
    {
        var workflow = await RunCommandAsync(Command());
        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = "boom" }, 0, CancellationToken.None);
        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 2, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = "boom" }, 0, CancellationToken.None);
        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 3, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = "boom" }, 0, CancellationToken.None);

        Assert.Equal(WorkflowStatuses.WaitingForHuman, (await WorkflowAsync(workflow.Id)).Status);
        Assert.Contains(await AppendedAsync(), e =>
            e is PublishLabel { Remove: false, Label: "awaiting-user", WorkflowId: var w } && w == workflow.Id);
    }

    [Fact]
    public async Task A_re_park_after_a_resume_applies_the_overlay_again()
    {
        // an incomplete-delivery park (overlay on), the user resumes (overlay removed), the
        // next round parks again too — the issue must show awaiting-user again
        var workflow = await RunCommandAsync(Command());
        await _orchestrator.HandleEscalationAsync(
            new ClarificationRequested { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1 },
            causationId: 11, CancellationToken.None);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, (await WorkflowAsync(workflow.Id)).Status);
        await SettleParkedRunAsync(1);

        await _orchestrator.HandleUserCommandAsync(Command("/resume", text: "try again"), 0, CancellationToken.None);
        Assert.Equal(WorkflowStatuses.Working, (await WorkflowAsync(workflow.Id)).Status);

        await _orchestrator.HandleEscalationAsync(
            new ClarificationRequested { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 2 },
            causationId: 12, CancellationToken.None);

        var overlayAdds = (await AppendedAsync()).OfType<PublishLabel>().Where(l => l is { Remove: false, Label: "awaiting-user" }).ToList();
        Assert.Equal(2, overlayAdds.Count); // distinct park occurrences, each applied once
    }

    [Fact]
    public async Task Escalation_parks_the_workflow_and_stops_the_run()
    {
        var workflow = await RunCommandAsync(Command());

        await EscalateAsync(workflow.Id, 1);

        Assert.Contains(await AppendedAsync(), e => e is RunStopRequested);
        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, workflow.Status);
        // the escalation publishes nothing (T4): the agent's own gh comment is the
        // user-visible content — the control plane only parks, labels, and stops
        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishComment);
    }

    /// <summary>The Resume-rejection predate: the escalated run has NOT settled — here it
    /// is claimed-but-running (Processing), the only shape a real escalation can have.</summary>
    private async Task EscalateAsync(Guid workflowId, long runId)
    {
        // escalations come from a running agent — the run is claimed before it can escalate
        await _orchestrator.HandleRunProcessingAsync(
            new RunProcessing { RunId = runId, WorkflowId = workflowId, Owner = "o", Repo = "r", ItemNumber = 1 }, 0, CancellationToken.None);
        await _orchestrator.HandleEscalationAsync(
            new ClarificationRequested { Owner = "o", Repo = "r", ItemNumber = 1, RunId = runId, CommentUrl = "https://github.com/o/r/issues/1#issuecomment-9" },
            0, CancellationToken.None);
    }

    /// <summary>The Run Worker's response to the stop request: the parked Run settles cancelled.</summary>
    private async Task SettleParkedRunAsync(long runId)
    {
        await _orchestrator.HandleRunCancelledAsync(new RunCancelled { RunId = runId, Owner = "o", Repo = "r", ItemNumber = 1 }, 0, CancellationToken.None);
    }

    [Fact]
    public async Task Resume_while_the_parked_run_has_not_settled_is_rejected()
    {
        var workflow = await RunCommandAsync(Command());
        await EscalateAsync(workflow.Id, 1);
        var runsBefore = (await AppendedAsync()).OfType<RunScheduled>().Count();

        await _orchestrator.HandleUserCommandAsync(Command("/resume", text: "the answer"), 0, CancellationToken.None);

        // two Runs on one Workflow at once would break the one-active-run invariant
        Assert.Equal(runsBefore, (await AppendedAsync()).OfType<RunScheduled>().Count());
        Assert.Contains(await AppendedAsync(), e =>
            e is PublishComment { Body: var b } && b.Contains("command rejected"));
        Assert.Equal(WorkflowStatuses.WaitingForHuman, (await WorkflowAsync(workflow.Id)).Status);
    }

    [Fact]
    public async Task Resume_releases_the_parked_workflow_with_a_fresh_run()
    {
        var workflow = await RunCommandAsync(Command());
        var runCountBefore = (await AppendedAsync()).OfType<RunScheduled>().Count();

        await EscalateAsync(workflow.Id, 1);
        await SettleParkedRunAsync(1);

        await _orchestrator.HandleUserCommandAsync(Command("/resume", text: "the answer"), 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Working, workflow.Status);
        Assert.Equal(runCountBefore + 1, (await AppendedAsync()).OfType<RunScheduled>().Count());

        // the reply text reaches the new Run's input verbatim (the trailing-context fix)
        var resumed = (await AppendedAsync()).OfType<RunScheduled>().Last();
        Assert.Equal("the answer", resumed.Input.Command);
    }

    [Fact]
    public async Task Resume_without_a_parked_workflow_is_rejected()
    {
        await RunCommandAsync(Command()); // a run is processing

        await _orchestrator.HandleUserCommandAsync(Command("/resume"), 0, CancellationToken.None);

        Assert.Contains(await AppendedAsync(), e =>
            e is PublishComment { Body: var b } && b.Contains("nothing to resume"));
    }

    [Fact]
    public async Task A_second_start_on_a_delivered_workflow_schedules_round_2()
    {
        var workflow = await RunCommandAsync(Command());
        await DeliverRunAsync(workflow);
        Assert.Equal(WorkflowStatuses.Delivered, (await WorkflowAsync(workflow.Id)).Status);
        var runsBefore = (await AppendedAsync()).OfType<RunScheduled>().Count();

        await _orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Working, workflow.Status);
        Assert.Equal(runsBefore + 1, (await AppendedAsync()).OfType<RunScheduled>().Count());
    }

    [Fact]
    public async Task A_second_start_on_a_cancelled_workflow_schedules_round_2()
    {
        var workflow = await RunCommandAsync(Command());
        await _orchestrator.HandleUserCommandAsync(Command("/stop"), 0, CancellationToken.None);
        await _orchestrator.HandleRunCancelledAsync(new RunCancelled { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1 }, 0, CancellationToken.None);
        var runsBefore = (await AppendedAsync()).OfType<RunScheduled>().Count();

        await _orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);

        Assert.Equal(WorkflowStatuses.Working, (await WorkflowAsync(workflow.Id)).Status);
        Assert.Equal(runsBefore + 1, (await AppendedAsync()).OfType<RunScheduled>().Count());
    }

    [Fact]
    public async Task Item_closes_the_workflow_and_stops_runs()
    {
        var workflow = await RunCommandAsync(Command());
        // the in-flight shape (the queued-run close is the cancel-pending path, its own test)
        await _orchestrator.HandleRunProcessingAsync(
            new RunProcessing { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1 }, 0, CancellationToken.None);
        await _orchestrator.HandleItemClosedAsync(new ItemClosed { Owner = "o", Repo = "r", Number = 1 }, 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Closed, workflow.Status);
        Assert.Contains(await AppendedAsync(), e => e is RunStopRequested);
        // the workflow-terminal VM beat (ADR-0010): the release follows the stop request
        var release = Assert.Single(await AppendedAsync(), e => e is WorkflowVmReleaseRequested) as WorkflowVmReleaseRequested;
        Assert.Equal(workflow.Id, release!.WorkflowId);
        Assert.Equal("closed", release.Reason);
    }

    [Fact]
    public async Task A_round_2_failure_retries_with_a_fresh_budget()
    {
        var workflow = await RunCommandAsync(Command());
        await DeliverRunAsync(workflow);
        Assert.Equal(WorkflowStatuses.Delivered, (await WorkflowAsync(workflow.Id)).Status);
        await _orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None); // round 2
        var runsBefore = (await AppendedAsync()).OfType<RunScheduled>().Count();

        // the delivered round's succeeded run does not eat the round-2 budget: the first
        // round-2 failure still retries (per-Workflow policy, budget since the last success)
        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = 2, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = "boom" }, 0, CancellationToken.None);

        Assert.Equal(runsBefore + 1, (await AppendedAsync()).OfType<RunScheduled>().Count());
        Assert.Equal(WorkflowStatuses.Working, (await WorkflowAsync(workflow.Id)).Status);
    }

    // ---- session continuation (profile_resume_session) -------------------------

    [Fact]
    public async Task A_worker_profile_resume_continues_the_previous_runs_pi_session()
    {
        // profile_resume_session: the azh-worker default → the resumed Run inherits the
        // previous SessionId
        var orchestrator = new Orchestrator(_state, _log, _log, _log,
            Options.Create(TestOptions()),
            NullLogger<Orchestrator>.Instance);
        await orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);
        var first = (await AppendedAsync()).OfType<RunScheduled>().Single();

        await orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = first.RunId },
            0, CancellationToken.None);
        await SettleParkedRunAsync(first.RunId!.Value);
        await orchestrator.HandleUserCommandAsync(Command("/resume"), 0, CancellationToken.None);

        var resumed = (await AppendedAsync()).OfType<RunScheduled>().Last();
        Assert.NotEqual(first.RunId, resumed.RunId);
        Assert.Equal(first.Input.SessionId, resumed.Input.SessionId);
        Assert.Equal(first.RunId, resumed.Input.ResumeRunId);
    }

    [Fact]
    public async Task A_second_resume_keeps_the_session_home_anchor()
    {
        // the session file lives in the FIRST run's tree: every hop must keep pointing at it,
        // not at the immediately previous run (whose tree never held the file)
        var orchestrator = new Orchestrator(_state, _log, _log, _log,
            Options.Create(TestOptions()),
            NullLogger<Orchestrator>.Instance);
        await orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);
        var first = (await AppendedAsync()).OfType<RunScheduled>().Single();

        await orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = first.RunId },
            0, CancellationToken.None);
        await SettleParkedRunAsync(first.RunId!.Value);
        await orchestrator.HandleUserCommandAsync(Command("/resume"), 0, CancellationToken.None);
        var second = (await AppendedAsync()).OfType<RunScheduled>().Last();

        await orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = second.RunId },
            0, CancellationToken.None);
        await SettleParkedRunAsync(second.RunId!.Value);
        await orchestrator.HandleUserCommandAsync(Command("/resume"), 0, CancellationToken.None);

        var third = (await AppendedAsync()).OfType<RunScheduled>().Last();
        Assert.Equal(first.Input.SessionId, third.Input.SessionId);
        Assert.Equal(first.RunId, third.Input.ResumeRunId); // the anchor, not run 2
        // ADR-0009: every run row gets a fresh GUID, but the session-home's provisioning
        // name is inherited unchanged — the mount stays fixed on the anchor's tree
        Assert.Equal(first.Input.RunGuid, third.Input.ResumeRunGuid);
        Assert.NotEqual(first.Input.RunGuid, third.Input.RunGuid);
        // every hop is a new Run row on the SAME Workflow: the Workflow's GUID is shared
        Assert.Equal(first.WorkflowId, third.WorkflowId);
    }

    [Fact]
    public async Task A_resume_of_a_non_continuing_profile_starts_a_fresh_session()
    {
        // the stub is not in profile_resume_session (its one-shot runs never resume)
        var orchestrator = new Orchestrator(_state, _log, _log, _log,
            Options.Create(TestOptions(o => o.WorkerProfile = "stub")),
            NullLogger<Orchestrator>.Instance);
        await orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);
        var first = (await AppendedAsync()).OfType<RunScheduled>().Single();

        var workflow = await WorkflowAsync(first.WorkflowId!.Value);
        await orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = first.RunId },
            0, CancellationToken.None);
        await SettleParkedRunAsync(first.RunId!.Value);
        await orchestrator.HandleUserCommandAsync(Command("/resume"), 0, CancellationToken.None);

        var resumed = (await AppendedAsync()).OfType<RunScheduled>().Last();
        Assert.NotEqual(first.Input.SessionId, resumed.Input.SessionId);
        Assert.Null(resumed.Input.ResumeRunId);
    }

    [Fact]
    public async Task A_resume_with_resume_session_configured_continues_the_persisted_session()
    {
        // the acceptance path: /resume starts a new Run that restores the same persisted
        // session (deploy config: profile_resume_session.<profile> = true)
        var orchestrator = new Orchestrator(_state, _log, _log, _log,
            Options.Create(TestOptions(o =>
            {
                o.WorkerProfile = "custom";
                o.ProfileResumeSession = new Dictionary<string, bool> { ["custom"] = true };
            })),
            NullLogger<Orchestrator>.Instance);
        await orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);
        var first = (await AppendedAsync()).OfType<RunScheduled>().Single();

        await orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = first.RunId },
            0, CancellationToken.None);
        await SettleParkedRunAsync(first.RunId!.Value);
        await orchestrator.HandleUserCommandAsync(Command("/resume", text: "the answer"), 0, CancellationToken.None);

        var resumed = (await AppendedAsync()).OfType<RunScheduled>().Last();
        Assert.NotEqual(first.RunId, resumed.RunId);
        Assert.Equal(first.Input.SessionId, resumed.Input.SessionId); // same persisted session
        Assert.Equal(first.RunId, resumed.Input.ResumeRunId);
        Assert.Equal("the answer", resumed.Input.Command); // the reply text is in the input
    }

    [Fact]
    public async Task A_second_start_on_a_closed_workflow_schedules_round_2()
    {
        var workflow = await RunCommandAsync(Command());
        await _orchestrator.HandleItemClosedAsync(new ItemClosed { Owner = "o", Repo = "r", Number = 1 }, 0, CancellationToken.None);
        await SettleParkedRunAsync(1); // the closed workflow's stop settles cancelled
        Assert.Equal(WorkflowStatuses.Closed, (await WorkflowAsync(workflow.Id)).Status);
        var runsBefore = (await AppendedAsync()).OfType<RunScheduled>().Count();

        await _orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);

        Assert.Equal(WorkflowStatuses.Working, (await WorkflowAsync(workflow.Id)).Status);
        Assert.Equal(runsBefore + 1, (await AppendedAsync()).OfType<RunScheduled>().Count());
    }

    [Fact]
    public async Task A_resumed_run_continues_the_agent_branch_and_pins_the_review_head()
    {
        var workflow = await RunCommandAsync(Command());
        await DeliverRunAsync(workflow);
        await _orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None); // round 2
        var round2 = (await AppendedAsync()).OfType<RunScheduled>().Last();
        await _orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = round2.RunId },
            0, CancellationToken.None);
        await SettleParkedRunAsync(round2.RunId!.Value);
        // new commits on the linked PR (the workflow's head PR) pin the revision the resumed run reviews
        await _orchestrator.HandlePrUpdatedAsync(new PrUpdated { Owner = "o", Repo = "r", PrNumber = 28, HeadSha = "cafe01" }, 0, CancellationToken.None);

        await _orchestrator.HandleUserCommandAsync(Command("/resume"), 0, CancellationToken.None);

        var resumed = (await AppendedAsync()).OfType<RunScheduled>().Last();
        Assert.Equal("ai/1", resumed.Input.AgentBranch); // the branch the resume continues
        Assert.Equal("cafe01", resumed.Input.ReviewHeadSha); // the pinned revision
        Assert.Equal(28, resumed.Input.PrNumber); // the workflow's real head PR
    }

    [Fact]
    public async Task Pr_updated_pins_the_head_revision_on_the_workflow()
    {
        var workflow = await RunCommandAsync(Command());
        await DeliverRunAsync(workflow);

        await _orchestrator.HandlePrUpdatedAsync(new PrUpdated { Owner = "o", Repo = "r", PrNumber = 28, HeadSha = "cafe01" }, 0, CancellationToken.None);

        Assert.Equal("cafe01", (await WorkflowAsync(workflow.Id)).HeadSha);
    }

    // ---- review wake (T5) -----------------------------------------------------------

    /// <summary>Drives the run to delivery the T3 way: the agent reported its PR (run 1's
    /// pr_reported event on the log), run completion records the head PR and flips
    /// `delivered` — the state a review on the PR finds when the worker is idle.</summary>
    private async Task<WorkflowRow> DeliverAsync(WorkflowRow workflow)
    {
        await DeliverRunAsync(workflow);
        return await WorkflowAsync(workflow.Id);
    }

    /// <summary>The delivery path under test: a reported PR + run completion.</summary>
    private async Task DeliverRunAsync(WorkflowRow workflow, long runId = 1, string branch = "ai/1", long prNumber = 28)
    {
        await _log.AppendAsync(new PrCreationReported
        {
            Owner = "o", Repo = "r", ItemNumber = workflow.ItemNumber, RunId = runId,
            PrUrl = $"https://github.com/o/r/pull/{prNumber}",
        }, CancellationToken.None);
        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = runId, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = workflow.ItemNumber, Branch = branch, CommitSha = "c0ffee" }, 0, CancellationToken.None);
    }

    private static ReviewAdded Review(long prNumber = 28, long reviewId = 900, string body = "fix the naming") =>
        new() { Owner = "o", Repo = "r", PrNumber = prNumber, ReviewId = reviewId, Author = "u", Verdict = "CHANGES_REQUESTED", Body = body };

    [Fact]
    public async Task A_review_on_the_linked_pr_wakes_an_idle_delivered_workflow()
    {
        var workflow = await DeliverAsync(await RunCommandAsync(Command()));
        var first = (await AppendedAsync()).OfType<RunScheduled>().Single();

        await _orchestrator.HandleReviewAddedAsync(Review(), 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Working, workflow.Status);
        Assert.Equal(2, (await AppendedAsync()).OfType<RunScheduled>().Count());

        // the wake is a resume-like run: the PR number and the review head pin (the
        // completed run's revision), the agent branch and the persisted session continue
        var woken = (await AppendedAsync()).OfType<RunScheduled>().Last();
        Assert.Equal(28, woken.Input.PrNumber);
        Assert.Equal("c0ffee", woken.Input.ReviewHeadSha);
        Assert.Equal("ai/1", woken.Input.AgentBranch);
        Assert.Contains("fix the naming", woken.Input.Command);
        Assert.Equal(first.Input.SessionId, woken.Input.SessionId);
        Assert.Equal(first.RunId, woken.Input.ResumeRunId);

        // a wake from a delivered workflow carries no awaiting-user overlay release
        Assert.DoesNotContain(await AppendedAsync(), e =>
            e is PublishLabel { Remove: true, Label: "awaiting-user" });
    }

    [Fact]
    public async Task A_redelivered_review_creates_no_second_run()
    {
        var workflow = await DeliverAsync(await RunCommandAsync(Command()));
        await _orchestrator.HandleReviewAddedAsync(Review(), 0, CancellationToken.None);

        // the same review delivered again (queue redelivery) — the workflow is working now
        await _orchestrator.HandleReviewAddedAsync(Review(), 0, CancellationToken.None);

        Assert.Equal(WorkflowStatuses.Working, (await WorkflowAsync(workflow.Id)).Status);
        Assert.Equal(2, (await AppendedAsync()).OfType<RunScheduled>().Count());
    }

    [Fact]
    public async Task A_review_while_a_run_is_active_is_ignored()
    {
        var workflow = await DeliverAsync(await RunCommandAsync(Command()));
        await _orchestrator.HandleReviewAddedAsync(Review(), 0, CancellationToken.None); // wakes; run 2 is scheduled
        var runsAfterWake = (await AppendedAsync()).OfType<RunScheduled>().Count();

        // a later review lands while that Run is active: ignored — feedback goes via /resume
        await _orchestrator.HandleReviewAddedAsync(Review(reviewId: 901, body: "also this"), 0, CancellationToken.None);

        Assert.Equal(runsAfterWake, (await AppendedAsync()).OfType<RunScheduled>().Count());
        Assert.Equal(WorkflowStatuses.Working, (await WorkflowAsync(workflow.Id)).Status);
    }

    [Fact]
    public async Task A_review_never_wakes_a_cancelled_or_closed_workflow()
    {
        var workflow = await DeliverAsync(await RunCommandAsync(Command()));
        await _orchestrator.HandleUserCommandAsync(Command("/stop"), 0, CancellationToken.None);
        var runsAfterStop = (await AppendedAsync()).OfType<RunScheduled>().Count();

        // /stop cancelled the workflow deliberately — a review restarts nothing
        await _orchestrator.HandleReviewAddedAsync(Review(), 0, CancellationToken.None);

        Assert.Equal(WorkflowStatuses.Cancelled, (await WorkflowAsync(workflow.Id)).Status);
        Assert.Equal(runsAfterStop, (await AppendedAsync()).OfType<RunScheduled>().Count());
    }

    [Fact]
    public async Task A_review_on_an_unknown_pr_never_wakes_anything()
    {
        await RunCommandAsync(Command()); // no PR published — no linked workflow

        await _orchestrator.HandleReviewAddedAsync(Review(prNumber: 77), 0, CancellationToken.None);

        Assert.Single((await AppendedAsync()).OfType<RunScheduled>());
    }

    [Fact]
    public async Task A_review_wake_from_waiting_for_human_releases_the_awaiting_user_overlay()
    {
        var workflow = await DeliverAsync(await RunCommandAsync(Command()));
        await _orchestrator.HandleEscalationAsync(
            new ClarificationRequested { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1 },
            0, CancellationToken.None);
        await SettleParkedRunAsync(1);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, (await WorkflowAsync(workflow.Id)).Status);

        await _orchestrator.HandleReviewAddedAsync(Review(), 0, CancellationToken.None);

        Assert.Equal(WorkflowStatuses.Working, (await WorkflowAsync(workflow.Id)).Status);
        Assert.Equal(2, (await AppendedAsync()).OfType<RunScheduled>().Count());
        Assert.Contains(await AppendedAsync(), e =>
            e is PublishLabel { Remove: true, Label: "awaiting-user" });
    }

    [Fact]
    public async Task Pr_updated_alone_never_schedules_a_run()
    {
        var workflow = await DeliverAsync(await RunCommandAsync(Command()));

        await _orchestrator.HandlePrUpdatedAsync(new PrUpdated { Owner = "o", Repo = "r", PrNumber = 28, HeadSha = "cafe01" }, 0, CancellationToken.None);

        Assert.Single((await AppendedAsync()).OfType<RunScheduled>());
        Assert.Equal(WorkflowStatuses.Delivered, (await WorkflowAsync(workflow.Id)).Status);
        Assert.Equal("cafe01", (await WorkflowAsync(workflow.Id)).HeadSha); // the pin still lands
    }
}
