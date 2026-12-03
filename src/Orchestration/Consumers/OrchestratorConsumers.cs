using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Orchestration.State;

namespace PiAgent.Orchestration.Consumers;

/// <summary>Commands and closure — the admission side.</summary>
public sealed class OrchestratorInbound(Orchestrator core) : IEventConsumer
{
    public Type[] Consumes { get; } =
    [
        typeof(UserCommand), typeof(ItemClosed),
    ];

    public string Name => "OrchestratorInbound";

    public Task HandleAsync(IEvent evt, int attempt, long causationId, CancellationToken ct) => evt switch
    {
        UserCommand command => core.HandleUserCommandAsync(command, causationId, ct),
        ItemClosed closed => core.HandleItemClosedAsync(closed, causationId, ct),
        _ => Task.CompletedTask,
    };
}

/// <summary>Run lifecycle: the state machine's spine.</summary>
public sealed class OrchestratorRuns(Orchestrator core) : IEventConsumer
{
    public Type[] Consumes { get; } =
    [
        typeof(RunProcessing), typeof(RunCompleted), typeof(RunFailed), typeof(RunCancelled),
    ];

    public string Name => "OrchestratorRuns";

    public Task HandleAsync(IEvent evt, int attempt, long causationId, CancellationToken ct) => evt switch
    {
        RunProcessing processing => core.HandleRunProcessingAsync(processing, causationId, ct),
        RunCompleted completed => core.HandleRunCompletedAsync(completed, causationId, ct),
        RunFailed failed => core.HandleRunFailedAsync(failed, causationId, ct),
        RunCancelled cancelled => core.HandleRunCancelledAsync(cancelled, causationId, ct),
        _ => Task.CompletedTask,
    };
}

/// <summary>Agent tool events + publication beats (the loop's mid-flight signals).</summary>
public sealed class OrchestratorAgent(Orchestrator core) : IEventConsumer
{
    private const string ResumeHint = "\n\nReply with `@bot /resume <answer>`.";
    private const string ResumeHintWhenRestored = "\n\nReply with `@bot /resume` once restored.";

    public Type[] Consumes { get; } =
    [
        typeof(SpecsSubmitted), typeof(PrDescriptionSubmitted),
        typeof(ClarificationRequested), typeof(BlockerReported),
        typeof(ReviewDecisionRequested), typeof(EnvIssueReported), typeof(CriteriaClarificationRequested),
        typeof(PlanSaved), typeof(RequirementsSubmitted), typeof(BugReported), typeof(TestsPassed),
        typeof(ReviewCommentsSubmitted), typeof(ProgressReported),
        typeof(PrUpdated), typeof(PrPublished), typeof(PublishFailed),
    ];

    public string Name => "OrchestratorAgent";

    public Task HandleAsync(IEvent evt, int attempt, long causationId, CancellationToken ct) => evt switch
    {
        SpecsSubmitted specs => core.HandleSpecsSubmittedAsync(specs, causationId, ct),
        PlanSaved plan => core.HandlePlanSavedAsync(plan, causationId, ct),
        RequirementsSubmitted requirements => core.HandleRequirementsSubmittedAsync(requirements, causationId, ct),
        BugReported bug => core.HandleBugReportedAsync(bug, causationId, ct),
        TestsPassed tests => core.HandleTestsPassedAsync(tests, causationId, ct),
        ReviewCommentsSubmitted comments => core.HandleReviewCommentsSubmittedAsync(comments, causationId, ct),
        ProgressReported progress => core.HandleProgressReportedAsync(progress, causationId, ct),
        // every escalation comment instructs the reply: /resume is the only release
        ClarificationRequested c => core.HandleEscalationAsync(c,
            $"clarification needed: {c.Question}{ResumeHint}", causationId, ct),
        BlockerReported b => core.HandleEscalationAsync(b,
            $"blocked: {b.Description}\n\n{string.Join('\n', b.Options.Select(o => $"- {o}"))}{ResumeHint}", causationId, ct),
        ReviewDecisionRequested r => core.HandleEscalationAsync(r,
            $"decision needed: {r.Issue}\n\n{string.Join('\n', r.Options.Select(o => $"- {o}"))}{ResumeHint}", causationId, ct),
        EnvIssueReported e => core.HandleEscalationAsync(e,
            $"environment issue: {e.Description} — needs: {e.WhatIsNeeded}{ResumeHintWhenRestored}", causationId, ct),
        CriteriaClarificationRequested c => core.HandleEscalationAsync(c,
            $"acceptance criteria need clarification: {c.Question}{ResumeHint}", causationId, ct),
        PrUpdated updated => core.HandlePrUpdatedAsync(updated, causationId, ct),
        PrPublished published => core.HandlePrPublishedAsync(published, causationId, ct),
        PublishFailed failed => core.HandlePublishFailedAsync(failed, causationId, ct),
        _ => Task.CompletedTask,
    };
}
