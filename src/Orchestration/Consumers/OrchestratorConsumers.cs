using Microsoft.Extensions.Logging;
using PiAgent.Events;
using PiAgent.Orchestration.State;

namespace PiAgent.Orchestration.Consumers;

/// <summary>Commands and closure — the admission side.</summary>
public sealed class OrchestratorInbound(Orchestrator core) : IEventConsumer
{
    public Type[] Consumes { get; } =
    [
        typeof(UserCommand), typeof(ItemClosed), typeof(ReviewAdded),
    ];

    public string Name => "OrchestratorInbound";

    public Task HandleAsync(IEvent evt, int attempt, long causationId, CancellationToken ct) => evt switch
    {
        UserCommand command => core.HandleUserCommandAsync(command, causationId, ct),
        ItemClosed closed => core.HandleItemClosedAsync(closed, causationId, ct),
        ReviewAdded review => core.HandleReviewAddedAsync(review, causationId, ct),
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

/// <summary>Agent tool events + PR pins (the loop's mid-flight signals). The PR-publication
/// beats died with the Publisher's PR machinery (T3) and the spec/escalation comment
/// publication died with the agent-authored content (T4): the signals park, label, and
/// settle only.</summary>
public sealed class OrchestratorAgent(Orchestrator core) : IEventConsumer
{
    public Type[] Consumes { get; } =
    [
        typeof(PrCreationReported),
        typeof(ClarificationRequested), typeof(BlockerReported),
        typeof(ReviewDecisionRequested), typeof(EnvIssueReported),
        typeof(ProgressReported),
        typeof(PrUpdated),
    ];

    public string Name => "OrchestratorAgent";

    public Task HandleAsync(IEvent evt, int attempt, long causationId, CancellationToken ct) => evt switch
    {
        PrCreationReported prReported => core.HandlePrCreationReportedAsync(prReported, causationId, ct),
        ProgressReported progress => core.HandleProgressReportedAsync(progress, causationId, ct),
        // the escalation markers publish nothing (T4): the agent's own gh comment is the
        // user-visible content; /resume is the only release
        ClarificationRequested c => core.HandleEscalationAsync(c, causationId, ct),
        BlockerReported b => core.HandleEscalationAsync(b, causationId, ct),
        ReviewDecisionRequested r => core.HandleEscalationAsync(r, causationId, ct),
        EnvIssueReported e => core.HandleEscalationAsync(e, causationId, ct),
        PrUpdated updated => core.HandlePrUpdatedAsync(updated, causationId, ct),
        _ => Task.CompletedTask,
    };
}
