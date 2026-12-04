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
            _state, _log, _log, Options.Create(new OrchestrationOptions
            {
                MaxRunRetries = 2,
                ProfileResumeSession = new Dictionary<string, bool> { ["azh-worker"] = true },
            }),
            NullLogger<Orchestrator>.Instance);
    }

    public async Task InitializeAsync()
    {
        await _fx.ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // reads go through a real unit of work; the handlers have already committed,
    // so an uncommitted (rolled-back) read transaction sees everything
    private async Task<WorkflowRow> WorkflowAsync(long workflowId)
    {
        await using var uow = await _state.Factory.BeginAsync(null, CancellationToken.None);
        return await _state.GetWorkflowAsync(workflowId, uow, CancellationToken.None);
    }

    private async Task<RunRow> RunAsync(long runId)
    {
        await using var uow = await _state.Factory.BeginAsync(null, CancellationToken.None);
        return await _state.GetRunAsync(runId, uow, CancellationToken.None);
    }

    private async Task<RunRow?> ActiveRunAsync(long workflowId)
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
        Assert.Equal("main", scheduled.Input.DefaultBranch); // fallback: no config entry
    }

    [Fact]
    public async Task Default_branch_comes_from_the_repositories_config()
    {
        var orchestrator = new Orchestrator(_state, _log, _log,
            Options.Create(new OrchestrationOptions
            {
                DefaultBranches = new Dictionary<string, string> { ["o/r"] = "develop" },
            }),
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
    public async Task Run_completed_records_the_git_facts_and_publishes_the_pr()
    {
        var workflow = await RunCommandAsync(Command());
        await _log.AppendAsync(new PrDescriptionSubmitted
        {
            Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = null, RunId = 1, Title = "The title", Body = "The body",
        }, CancellationToken.None);
        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = "ai/task-1", CommitSha = "c0ffee" }, 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Working, workflow.Status); // delivered when the PR lands
        Assert.Equal("ai/task-1", workflow.AgentBranch);
        Assert.Equal("c0ffee", workflow.HeadSha);

        // the PR publication carries the branch the run actually pushed and the payload
        // submit_pr_description delivered, not a synthesized title
        var publish = Assert.Single((await AppendedAsync()).OfType<PublishPr>());
        Assert.Equal("ai/task-1", publish.HeadBranch);
        Assert.Equal("main", publish.BaseBranch); // fallback: no config entry
        Assert.Equal("The title", publish.Title);
        Assert.Equal("The body", publish.Body);

        await _orchestrator.HandlePrPublishedAsync(
            new PrPublished { Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = 28 }, 0, CancellationToken.None);
        Assert.Equal(WorkflowStatuses.Delivered, (await WorkflowAsync(workflow.Id)).Status);
    }

    [Fact]
    public async Task Run_completed_without_a_description_publishes_a_generic_pr()
    {
        var workflow = await RunCommandAsync(Command());
        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = "ai/task-1", CommitSha = "c0ffee" }, 0, CancellationToken.None);

        var publish = Assert.Single((await AppendedAsync()).OfType<PublishPr>());
        Assert.Equal($"AI: start on #1", publish.Title);
    }

    [Fact]
    public async Task Run_completed_without_git_facts_parks_the_workflow_and_skips_the_pr_publication()
    {
        var workflow = await RunCommandAsync(Command());

        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = null, CommitSha = null }, 0, CancellationToken.None);

        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishPr);
        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, workflow.Status);
        Assert.Contains(await AppendedAsync(), e => e is PublishComment); // the notify comment
    }

    [Fact]
    public async Task Pr_creation_reported_records_the_head_pr_without_status_or_publication_change()
    {
        var workflow = await RunCommandAsync(Command());

        await _orchestrator.HandlePrCreationReportedAsync(
            new PrCreationReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, PrUrl = "https://github.com/o/r/pull/33" },
            0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(33, workflow.HeadPrNumber); // the same storage PrPublished feeds
        Assert.Equal(WorkflowStatuses.Working, workflow.Status); // delivered still only on PrPublished
        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishPr or PublishComment or PublishLabel);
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
        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishPr or PublishComment or PublishLabel);
    }

    [Fact]
    public async Task Run_completion_publishes_as_before_after_a_pr_report_and_pr_published_still_settles_the_head()
    {
        var workflow = await RunCommandAsync(Command());
        await _orchestrator.HandlePrCreationReportedAsync(
            new PrCreationReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, PrUrl = "https://github.com/o/r/pull/33" },
            0, CancellationToken.None);

        // the old path stays intact: the completion publishes the PR from the description
        // payload, the beat records the real number and flips delivered
        await _log.AppendAsync(new PrDescriptionSubmitted
        {
            Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = null, RunId = 1, Title = "The title", Body = "The body",
        }, CancellationToken.None);
        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = "ai/task-1", CommitSha = "c0ffee" }, 0, CancellationToken.None);

        var publish = Assert.Single((await AppendedAsync()).OfType<PublishPr>());
        Assert.Equal("The title", publish.Title);

        await _orchestrator.HandlePrPublishedAsync(
            new PrPublished { Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = 28 }, 0, CancellationToken.None);
        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Delivered, workflow.Status);
        Assert.Equal(28, workflow.HeadPrNumber); // the published beat is the source of truth
    }

    [Fact]
    public async Task Pr_published_records_the_real_pr_number_on_the_workflow()
    {
        var workflow = await RunCommandAsync(Command());

        await _orchestrator.HandlePrPublishedAsync(
            new PrPublished { Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = 28 }, 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(28, workflow.HeadPrNumber);
        Assert.Single((await AppendedAsync()).OfType<RunScheduled>()); // no run chained
    }

    [Fact]
    public async Task A_permanent_pr_publication_failure_parks_the_workflow()
    {
        var workflow = await RunCommandAsync(Command());
        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = "agent/1-fix", CommitSha = "c0ffee" }, 0, CancellationToken.None);

        await _orchestrator.HandlePublishFailedAsync(
            new PublishFailed
            {
                Owner = "o", Repo = "r", ItemNumber = 1,
                WorkflowId = workflow.Id, RunId = 1,
                IdempotencyKey = "pr:1:1", Cause = "gone",
            }, 0, CancellationToken.None);

        // processing is never a terminal state: the stranded Workflow parks for a human
        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, workflow.Status);
        Assert.Contains(await AppendedAsync(), e =>
            e is PublishComment
            {
                Body: var b, WorkflowId: var workflowId, RunId: var runId,
            } && b.Contains("publication failed")
                && workflowId == workflow.Id && runId == 1);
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
    public async Task A_retry_starts_a_fresh_session()
    {
        var workflow = await RunCommandAsync(Command());
        var first = Assert.Single((await AppendedAsync()).OfType<RunScheduled>());

        await _orchestrator.HandleRunFailedAsync(new RunFailed { RunId = first.RunId!.Value, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Cause = "boom" }, 0, CancellationToken.None);

        var retry = (await AppendedAsync()).OfType<RunScheduled>().Last();
        Assert.NotEqual(first.Input.SessionId, retry.Input.SessionId);
        Assert.Null(retry.Input.ResumeRunId);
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
        await _orchestrator.HandleUserCommandAsync(Command("/stop"), 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Cancelled, workflow.Status);
        Assert.Contains(await AppendedAsync(), e => e is RunStopRequested);
    }

    // ---- progress reports → status labels (T2) --------------------------------------

    [Fact]
    public async Task A_progress_report_sets_the_status_label_and_publishes_the_note()
    {
        var workflow = await RunCommandAsync(Command());

        await _orchestrator.HandleProgressReportedAsync(
            new ProgressReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, Status = "implementing", Note = "pushing the branch" },
            0, CancellationToken.None);

        var labels = (await AppendedAsync()).OfType<PublishLabel>().ToList();
        Assert.Contains(labels, l => l is { Remove: false, Label: "implementing" });
        Assert.Contains(await AppendedAsync(), e =>
            e is PublishComment { Body: "pushing the branch" });
        Assert.Equal(workflow.Id, labels.Single(l => l.Label == "implementing").WorkflowId);
        Assert.Equal(1, labels.Single(l => l.Label == "implementing").RunId);
    }

    [Fact]
    public async Task A_progress_report_replaces_the_previous_status_label()
    {
        await RunCommandAsync(Command());

        await _orchestrator.HandleProgressReportedAsync(
            new ProgressReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, Status = "implementing", Note = null },
            0, CancellationToken.None);

        // the fixed vocabulary carries one current status label: the switch removes the others
        var removed = (await AppendedAsync()).OfType<PublishLabel>().Where(l => l.Remove).Select(l => l.Label).ToList();
        Assert.Equal(["grilling", "writing-spec", "delivered"], removed);
        Assert.Single((await AppendedAsync()).OfType<PublishLabel>(), l => l is { Remove: false, Label: "implementing" });
        Assert.DoesNotContain(await AppendedAsync(), e => e is PublishComment); // no note → no comment
    }

    [Fact]
    public async Task An_unknown_status_is_logged_and_never_published()
    {
        await RunCommandAsync(Command());
        var labelsBefore = (await AppendedAsync()).OfType<PublishLabel>().Count();

        await _orchestrator.HandleProgressReportedAsync(
            new ProgressReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, Status = "frobnicating", Note = "look ma" },
            0, CancellationToken.None);

        // the agent never invents labels: the whole report (note included) is dropped
        Assert.Equal(labelsBefore, (await AppendedAsync()).OfType<PublishLabel>().Count());
        Assert.DoesNotContain(await AppendedAsync(), e =>
            e is PublishComment { Body: "look ma" });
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
        // a dead PR publication parks (overlay on), the user resumes (overlay removed), the
        // next round's PR publication dies too — the issue must show awaiting-user again
        var workflow = await RunCommandAsync(Command());
        await _orchestrator.HandlePublishFailedAsync(
            new PublishFailed { Owner = "o", Repo = "r", ItemNumber = 1, IdempotencyKey = "pr:1:1", Cause = "gone" }, causationId: 11, CancellationToken.None);
        Assert.Equal(WorkflowStatuses.WaitingForHuman, (await WorkflowAsync(workflow.Id)).Status);
        await SettleParkedRunAsync(1);

        await _orchestrator.HandleUserCommandAsync(Command("/resume", text: "try again"), 0, CancellationToken.None);
        Assert.Equal(WorkflowStatuses.Working, (await WorkflowAsync(workflow.Id)).Status);

        await _orchestrator.HandlePublishFailedAsync(
            new PublishFailed { Owner = "o", Repo = "r", ItemNumber = 1, IdempotencyKey = "pr:1:2", Cause = "gone" }, causationId: 12, CancellationToken.None);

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
    }

    private async Task EscalateAsync(long workflowId, long runId)
    {
        await _orchestrator.HandleEscalationAsync(
            new ClarificationRequested { Owner = "o", Repo = "r", ItemNumber = 1, RunId = runId, Question = "which scope?", Context = null },
            "clarification needed", 0, CancellationToken.None);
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
            e is PublishComment { Body: var b } && b.Contains("still scheduled"));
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
        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = "ai/1", CommitSha = "c0ffee" }, 0, CancellationToken.None);
        await _orchestrator.HandlePrPublishedAsync(
            new PrPublished { Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = 28 }, 0, CancellationToken.None);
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
        await _orchestrator.HandleItemClosedAsync(new ItemClosed { Owner = "o", Repo = "r", Number = 1 }, 0, CancellationToken.None);

        workflow = await WorkflowAsync(workflow.Id);
        Assert.Equal(WorkflowStatuses.Closed, workflow.Status);
        Assert.Contains(await AppendedAsync(), e => e is RunStopRequested);
    }

    [Fact]
    public async Task A_round_2_failure_retries_with_a_fresh_budget()
    {
        var workflow = await RunCommandAsync(Command());
        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = "ai/1", CommitSha = "c0ffee" }, 0, CancellationToken.None);
        await _orchestrator.HandlePrPublishedAsync(
            new PrPublished { Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = 28 }, 0, CancellationToken.None);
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
        var orchestrator = new Orchestrator(_state, _log, _log,
            Options.Create(new OrchestrationOptions()),
            NullLogger<Orchestrator>.Instance);
        await orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);
        var first = (await AppendedAsync()).OfType<RunScheduled>().Single();

        await orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = first.RunId, Description = "db missing", Cause = "blocked", Options = ["answer"] },
            "blocked", 0, CancellationToken.None);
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
        var orchestrator = new Orchestrator(_state, _log, _log,
            Options.Create(new OrchestrationOptions()),
            NullLogger<Orchestrator>.Instance);
        await orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);
        var first = (await AppendedAsync()).OfType<RunScheduled>().Single();

        await orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = first.RunId, Description = "db missing", Cause = "blocked", Options = ["answer"] },
            "blocked", 0, CancellationToken.None);
        await SettleParkedRunAsync(first.RunId!.Value);
        await orchestrator.HandleUserCommandAsync(Command("/resume"), 0, CancellationToken.None);
        var second = (await AppendedAsync()).OfType<RunScheduled>().Last();

        await orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = second.RunId, Description = "db missing", Cause = "blocked", Options = ["answer"] },
            "blocked", 0, CancellationToken.None);
        await SettleParkedRunAsync(second.RunId!.Value);
        await orchestrator.HandleUserCommandAsync(Command("/resume"), 0, CancellationToken.None);

        var third = (await AppendedAsync()).OfType<RunScheduled>().Last();
        Assert.Equal(first.Input.SessionId, third.Input.SessionId);
        Assert.Equal(first.RunId, third.Input.ResumeRunId); // the anchor, not run 2
    }

    [Fact]
    public async Task A_resume_of_a_non_continuing_profile_starts_a_fresh_session()
    {
        // the stub is not in profile_resume_session (its one-shot runs never resume)
        var orchestrator = new Orchestrator(_state, _log, _log,
            Options.Create(new OrchestrationOptions { WorkerProfile = "stub" }),
            NullLogger<Orchestrator>.Instance);
        await orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);
        var first = (await AppendedAsync()).OfType<RunScheduled>().Single();

        var workflow = await WorkflowAsync(first.WorkflowId!.Value);
        await orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = first.RunId, Description = "db missing", Cause = "blocked", Options = ["answer"] },
            "blocked", 0, CancellationToken.None);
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
        var orchestrator = new Orchestrator(_state, _log, _log,
            Options.Create(new OrchestrationOptions
            {
                WorkerProfile = "custom",
                ProfileResumeSession = new Dictionary<string, bool> { ["custom"] = true },
            }),
            NullLogger<Orchestrator>.Instance);
        await orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None);
        var first = (await AppendedAsync()).OfType<RunScheduled>().Single();

        await orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = first.RunId, Description = "db missing", Cause = "blocked", Options = ["answer"] },
            "blocked", 0, CancellationToken.None);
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
        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = "ai/1", CommitSha = "c0ffee" }, 0, CancellationToken.None);
        await _orchestrator.HandlePrPublishedAsync(
            new PrPublished { Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = 28 }, 0, CancellationToken.None);
        await _orchestrator.HandleUserCommandAsync(Command(), 0, CancellationToken.None); // round 2
        var round2 = (await AppendedAsync()).OfType<RunScheduled>().Last();
        await _orchestrator.HandleEscalationAsync(
            new BlockerReported { Owner = "o", Repo = "r", ItemNumber = 1, RunId = round2.RunId, Description = "db missing", Cause = "blocked", Options = ["answer"] },
            "blocked", 0, CancellationToken.None);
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
        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = "ai/1", CommitSha = "c0ffee" }, 0, CancellationToken.None);
        await _orchestrator.HandlePrPublishedAsync(
            new PrPublished { Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = 28 }, 0, CancellationToken.None);

        await _orchestrator.HandlePrUpdatedAsync(new PrUpdated { Owner = "o", Repo = "r", PrNumber = 28, HeadSha = "cafe01" }, 0, CancellationToken.None);

        Assert.Equal("cafe01", (await WorkflowAsync(workflow.Id)).HeadSha);
    }

    // ---- review wake (T5) -----------------------------------------------------------

    /// <summary>Drives a workflow to `delivered` with a real head PR: the state a review
    /// on the PR finds when the worker is idle.</summary>
    private async Task<WorkflowRow> DeliverAsync(WorkflowRow workflow)
    {
        await _orchestrator.HandleRunCompletedAsync(
            new RunCompleted { RunId = 1, WorkflowId = workflow.Id, Owner = "o", Repo = "r", ItemNumber = 1, Branch = "ai/1", CommitSha = "c0ffee" }, 0, CancellationToken.None);
        await _orchestrator.HandlePrPublishedAsync(
            new PrPublished { Owner = "o", Repo = "r", ItemNumber = 1, PrNumber = 28 }, 0, CancellationToken.None);
        return await WorkflowAsync(workflow.Id);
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
            new ClarificationRequested { Owner = "o", Repo = "r", ItemNumber = 1, RunId = 1, Question = "which scope?", Context = null },
            "clarification needed", 0, CancellationToken.None);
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
